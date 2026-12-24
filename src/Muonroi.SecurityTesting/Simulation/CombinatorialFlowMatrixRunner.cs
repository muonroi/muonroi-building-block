using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net.Http.Headers;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Executes the 4-Axis Combinatorial API Flow Matrix Engine (<c>MSEC303</c> and <c>MSEC308</c>) across
/// canonical multi-step chains (<c>C1</c>–<c>C9</c>) and adaptive Tier A random walks with causal pruning,
/// data-driven <see cref="FlowDataStateOracle"/> invariant evaluation (Laws 1–4), second-order canary
/// attribution, deterministic budgeting, honest per-chain oracle ledgers, and Delta-Debugging transcript shrinking.
/// </summary>
/// <param name="options">Optional security test options supplying simulation seed, budgets, depth, and explicit resource flow links.</param>
/// <param name="logger">Optional structured logger.</param>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class CombinatorialFlowMatrixRunner(
    MuonroiSecurityTestOptions? options = null,
    ILogger<CombinatorialFlowMatrixRunner>? logger = null) : ISecurityDeepSimulationModule
{
    private const int DefaultMaxRequests = 2000;
    private const int DefaultMaxFlowDepth = 4;
    private const int MaxC2CrossFamilyWritersPerConsumer = 6;
    private const int MaxC7BaselineProbesPerPersona = 24;
    private const int MaxPreflightProbesPerPersona = 8;
    private static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromMinutes(15);

    private static readonly SecurityPersonaDescriptor[] OperationalPreflightPersonas =
    [
        SecurityPersonaDescriptor.AuthorizedOwner,
        SecurityPersonaDescriptor.CrossTenantAttacker,
        SecurityPersonaDescriptor.IntraTenantNonOwner,
        SecurityPersonaDescriptor.InsufficientPermissionOrRole
    ];

    private const string TemplateCanaryToken = "{{1337*7331}}";
    private const string TemplateEvaluatedMarker = "9801547";
    private const string OutboundCanaryHost = "169.254.169.254";
    private const string OutboundCanaryPathToken = "muonroi-2nd-order";
    private const string SqlSecondOrderCanaryToken = "__MUONROI_TAINT_SECOND_ORDER_SQL__";
    private const string LogSecondOrderCanaryToken = "__MUONROI_SENSITIVE_SECOND_ORDER_LOG_991__";
    private const string OutputEncodingCanaryPrefix = "muonroi_xss_";

    private static readonly JsonSerializerOptions CheckpointJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string OutboundRenderingCanary =
        $"<img src=\"http://{OutboundCanaryHost}/latest/meta-data/{OutboundCanaryPathToken}\">";

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly HashSet<string> NumericMutationFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "amount",
        "price",
        "total",
        "quantity",
        "subtotal",
        "discount",
        "balance"
    };

    private static readonly HashSet<string> TextMutationFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "state",
        "notes",
        "description",
        "title",
        "name",
        "subject",
        "details",
        "content",
        "body"
    };

    private static readonly HashSet<string> ProtectedTerminalStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Approved",
        "Closed",
        "Locked",
        "Finalized",
        "Completed",
        "Settled",
        "Cancelled",
        "Canceled",
        "Archived",
        "Revoked"
    };

    private static readonly HashSet<string> OwnershipFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ownerId",
        "tenantId",
        "createdBy",
        "creatorUserId",
        "userId",
        "ownerUserId"
    };

    private static readonly HashSet<string> PrivilegeFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "role",
        "roles",
        "isAdmin",
        "isSuperAdmin",
        "userType",
        "permissions",
        "privilegeLevel"
    };

    private static readonly string[] RichTextFieldKeywords =
    [
        "html",
        "content",
        "body",
        "markdown",
        "article",
        "snippet",
        "markup",
        "template"
    ];

    private static readonly string[] RevokeRouteTokens =
    [
        "revoke",
        "logout",
        "signout",
        "sign-out",
        "invalidate"
    ];

    private static readonly string[] HtmlRenderRouteTokens =
    [
        "preview",
        "render",
        "export",
        "report",
        "html",
        "view"
    ];

    private static readonly string[] FallbackCanaryFields =
    [
        "displayName",
        "name",
        "bio",
        "description",
        "notes"
    ];

    private static readonly string[] AllChainTypes =
    [
        "C1",
        "C2",
        "C3",
        "C4",
        "C5",
        "C6",
        "C7",
        "C8",
        "C9",
        "TierA_RandomWalk"
    ];

    private readonly ResourceFlowGraphBuilder _graphBuilder = new();
    private readonly FlowTranscriptShrinker _shrinker = new();
    private readonly FluentValidationBoundaryExtractor _boundaryExtractor = new();

    /// <inheritdoc />
    public string Name => nameof(CombinatorialFlowMatrixRunner);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? context.HostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        ILogger activeLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<CombinatorialFlowMatrixRunner>>()
            ?? (ILogger)NullLogger<CombinatorialFlowMatrixRunner>.Instance;

        ulong seed = SimulationSeedResolver.ResolveForModule(context.HostContext, effectiveOptions);
        TimeSpan timeBudget = NormalizeTimeBudget(effectiveOptions.SimulationTimeBudget);
        int maxRequests = effectiveOptions.MaxSimulationRequests > 0
            ? effectiveOptions.MaxSimulationRequests
            : DefaultMaxRequests;
        int maxFlowDepth = effectiveOptions.MaxFlowDepth > 0
            ? effectiveOptions.MaxFlowDepth
            : DefaultMaxFlowDepth;

        ResourceFlowGraph flowGraph = _graphBuilder.Build(context.Graph, effectiveOptions.ResourceFlowLinks);
        ResourceValuePool valuePool = new(activeLogger);
        using ScopedEfSqlAuditListener sqlAuditListener = new();

        SimulationExecutionState state = new(
            context,
            effectiveOptions,
            activeLogger,
            seed,
            timeBudget,
            maxRequests,
            maxFlowDepth,
            valuePool,
            sqlAuditListener,
            flowGraph);

        // Pre-seed value pool from explicit SeededEntityIds, SimulationPropertyKeys.SeededResourceIds,
        // OwnerBaselinePayloadOverrides, and sibling Reader endpoints.
        await WarmupResourceValuePoolAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Y6: Verify operational health of AuthorizedOwner and attacker personas BEFORE running flow chains.
        await VerifyPersonasOperationalPreflightAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Tier S: High-yield multi-step combinatorial flow chains with causal pruning and Data-State Oracle.
        await ExecuteChainC1PostTransitionMutationAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC2SecondOrderCanaryAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC3CrossResourceReferencePivotAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC4UseAfterDeleteAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC6CrossEndpointConcurrentRaceAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC7SelfPrivilegeEscalationAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC8ReadModifyWriteFlowAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC9StoredOutputEncodingFlowAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Tier A: Deterministic causal lifecycle exploration + adaptive random walk with 4-law oracle & R12 runtime edges.
        if (effectiveOptions.EnableAdaptiveRandomWalk && effectiveOptions.MaxAdaptiveWalkChains > 0)
        {
            await ExecuteTierAAdaptiveRandomWalkAsync(
                    flowGraph,
                    state,
                    effectiveOptions,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            state.SetSkipReasonIfUnused("TierA_RandomWalk", "AdaptiveRandomWalkDisabled");
        }

        // C5 runs LAST so revoking a live owner token mid-flow never invalidates C1-C4, C6-C9, or Tier A.
        // Release reserved C5 budget right before C5 runs so C5 gets its slice even if earlier chains exhausted the main budget.
        state.ReleaseReservedC5Budget();
        await ExecuteChainC5PostRevokeWindowAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Y6 Criterion 4: End-of-run 401-only invariant for attacker personas.
        state.EnforceAttacker401OnlyInvariant();

        if (!string.IsNullOrWhiteSpace(effectiveOptions.SimulationCheckpointOutputPath))
        {
            await WriteSimulationCheckpointAsync(
                    effectiveOptions.SimulationCheckpointOutputPath,
                    state,
                    status: state.HaltedByMemoryWatchdog ? "HaltedByMemoryWatchdog" : "Completed",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        IReadOnlyDictionary<string, FlowChainTypeStats> statsByType = state.BuildChainTypeStatsSnapshot();
        IReadOnlyList<SecurityPersonaOperationalStatusRecord> personaStatuses = state.BuildPersonaOperationalStatusSnapshot();
        IReadOnlyList<SecurityPersonaResourceCapabilityRecord> personaEndpointCapabilities = state.BuildPersonaEndpointCapabilitiesSnapshot();
        IReadOnlyList<string> ownershipUnverifiedEndpoints = state.BuildOwnershipUnverifiedEndpointsSnapshot();

        bool tokenRevocationDeclared = !string.IsNullOrWhiteSpace(state.TokenRevocationEndpointId);
        bool hasTokenAuthenticatedEndpoints = context.Graph.Endpoints.Any(IsAuthenticatedEndpoint);
        bool isTokenAuthActive = IsTokenAuthActiveForRevocationWarning(context, state);
        string? tokenRevocationCoverageWarning =
            hasTokenAuthenticatedEndpoints
            && isTokenAuthActive
            && !tokenRevocationDeclared
            && !state.C5ObservedLiveRevocationFlip
                ? "C5 token revocation was not evaluated: TokenRevocationEndpointId is not declared for this token-authenticated application."
                : null;

        activeLogger.LogInformation(
            "[CombinatorialFlowMatrixRunner] Completed simulation (Seed={Seed}): Attempted={Attempted}, Completed={Completed}, Evaluated={Evaluated}, Probes={Probes}, Findings={Findings}, Transcripts={Transcripts}, OracleRecords={OracleRecords}, HaltedByMemoryWatchdog={Watchdog}.",
            seed,
            state.FlowChainsAttempted,
            state.FlowChainsCompleted,
            state.FlowChainsEvaluated,
            state.ProbesExecuted,
            state.Findings.Count,
            state.Transcripts.Count,
            state.OracleVerifications.Count,
            state.HaltedByMemoryWatchdog);

        int budgetExhaustedChainsCount = statsByType.Values.Sum(static s => s.BudgetExhausted);
        Dictionary<string, int> budgetExhaustedChainsByType = statsByType
            .Where(static kv => kv.Value.BudgetExhausted > 0)
            .ToDictionary(static kv => kv.Key, static kv => kv.Value.BudgetExhausted, StringComparer.OrdinalIgnoreCase);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = state.Findings,
            FlowChainsExecuted = state.FlowChainsCompleted,
            FlowChainsAttempted = state.FlowChainsAttempted,
            FlowChainsCompleted = state.FlowChainsCompleted,
            FlowChainsEvaluated = state.FlowChainsEvaluated,
            ProbesExecuted = state.ProbesExecuted,
            Transcripts = state.Transcripts,
            OracleVerifications = state.OracleVerifications,
            FlowChainsByType = statsByType,
            FlowGraphEdgesBySource = flowGraph.EdgesBySource,
            EndpointArchetypeSummary = ResourceFlowGraphBuilder.BuildArchetypeSummary(flowGraph),
            SimulationSeed = seed,
            PersonaOperationalStatuses = personaStatuses,
            PersonaResourceCapabilities = personaEndpointCapabilities,
            PersonaEndpointCapabilities = personaEndpointCapabilities,
            OwnershipUnverifiedEndpoints = ownershipUnverifiedEndpoints,
            TokenRevocationEndpointDeclared = tokenRevocationDeclared,
            TokenRevocationCoverageWarning = tokenRevocationCoverageWarning,
            MaxSimulationRequests = maxRequests,
            BudgetExhaustedChainsCount = budgetExhaustedChainsCount,
            BudgetExhaustedChainsByType = budgetExhaustedChainsByType
        };
    }

    // =========================================================================
    // Y6: Attacker & Owner Persona Operational Preflight + Mid-Run Re-Check
    // =========================================================================
    private static bool IsAttackerPersona(SecurityPersonaDescriptor persona) => persona is
        SecurityPersonaDescriptor.CrossTenantAttacker
        or SecurityPersonaDescriptor.IntraTenantNonOwner
        or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

    private static bool IsAuthenticatedEndpoint(MApiSecurityEndpointNode endpoint) =>
        !endpoint.EndpointAuth.HasAllowAnonymous
        && !endpoint.EndpointAuth.HasPublicEndpointAttribute
        && !IsInfrastructureHealthRoute(endpoint.Transport.RouteTemplate);

    private static bool HasNoAuthMaterial(SecurityAuthEnvelope envelope)
    {
        if (envelope.Persona == SecurityPersonaDescriptor.Anonymous)
        {
            return false;
        }

        bool hasBearer = !string.IsNullOrWhiteSpace(envelope.BearerToken);
        bool hasHeaders = envelope.Headers.Any(static kv => !string.IsNullOrWhiteSpace(kv.Value));
        bool hasCookies = envelope.Cookies.Any(static kv => !string.IsNullOrWhiteSpace(kv.Value));
        bool hasQuery = envelope.QueryParameters.Any(static kv => !string.IsNullOrWhiteSpace(kv.Value));
        return !hasBearer && !hasHeaders && !hasCookies && !hasQuery;
    }

    private static bool HasExplicitRoleOrPermissionGate(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.Roles.Count > 0
        || endpoint.EndpointAuth.Permissions.Count > 0
        || (endpoint.Mediator is not null
            && (endpoint.Mediator.Roles.Count > 0 || endpoint.Mediator.Permissions.Count > 0));

    private static List<ClassifiedEndpointNode> DiversifyByFamily(
        IEnumerable<ClassifiedEndpointNode> orderedNodes)
    {
        List<ClassifiedEndpointNode> source = orderedNodes.ToList();
        if (source.Count <= 1)
        {
            return source;
        }

        List<ClassifiedEndpointNode> diversified = [];
        HashSet<string> seenFamilies = new(StringComparer.OrdinalIgnoreCase);
        List<ClassifiedEndpointNode> overflow = [];

        foreach (ClassifiedEndpointNode node in source)
        {
            if (seenFamilies.Add(node.ResourceFamily))
            {
                diversified.Add(node);
            }
            else
            {
                overflow.Add(node);
            }
        }

        diversified.AddRange(overflow);
        return diversified;
    }

    private static ClassifiedEndpointNode? FindMatchingDeclaredOperationalEndpoint(
        ResourceFlowGraph flowGraph,
        string declaredEndpointSpec)
    {
        string trimmed = declaredEndpointSpec.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        ClassifiedEndpointNode? exactId = flowGraph.Nodes.FirstOrDefault(
            n => string.Equals(n.Endpoint.EndpointId, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null)
        {
            return exactId;
        }

        string normalizedRoute = trimmed.TrimEnd('/');
        return flowGraph.Nodes.FirstOrDefault(
            n => string.Equals((n.Endpoint.Transport.RouteTemplate ?? string.Empty).TrimEnd('/'), normalizedRoute, StringComparison.OrdinalIgnoreCase));
    }

    private static List<(ClassifiedEndpointNode Node, bool IsExplicit)> BuildOperationalPreflightCandidates(
        ResourceFlowGraph flowGraph,
        SecurityPersonaDescriptor persona,
        SimulationExecutionState state)
    {
        List<(ClassifiedEndpointNode Node, bool IsExplicit)> candidates = [];
        HashSet<string> seenEndpointIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> privilegeGrantIds = new(
            flowGraph.PrivilegeGrants.Select(static g => g.Endpoint.EndpointId),
            StringComparer.OrdinalIgnoreCase);

        void TryAdd(ClassifiedEndpointNode? node, bool isExplicit)
        {
            if (node is null || candidates.Count >= MaxPreflightProbesPerPersona)
            {
                return;
            }

            if (seenEndpointIds.Add(node.Endpoint.EndpointId))
            {
                candidates.Add((node, isExplicit));
            }
        }

        // Priority 0: Explicitly declared operational check endpoint for this persona.
        if (state.TryGetPersonaOperationalCheckEndpoint(persona, out string? declaredSpec)
            && !string.IsNullOrWhiteSpace(declaredSpec))
        {
            ClassifiedEndpointNode? declaredNode = FindMatchingDeclaredOperationalEndpoint(flowGraph, declaredSpec);
            if (declaredNode is not null
                && IsAuthenticatedEndpoint(declaredNode.Endpoint)
                && !IsRevokeOrLogoutEndpoint(declaredNode)
                && !IsDeclaredRevocationEndpoint(declaredNode, state))
            {
                TryAdd(declaredNode, isExplicit: true);
            }
        }

        // Priority 1 (a): Authenticated GET endpoints with NO route placeholders (non-mutating, fast).
        IEnumerable<ClassifiedEndpointNode> parameterlessGets = flowGraph.Nodes
            .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                && string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(n.Endpoint)
                && !privilegeGrantIds.Contains(n.Endpoint.EndpointId)
                && !IsRevokeOrLogoutEndpoint(n)
                && !IsDeclaredRevocationEndpoint(n, state))
            .OrderBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase);

        foreach (ClassifiedEndpointNode getNode in DiversifyByFamily(parameterlessGets))
        {
            TryAdd(getNode, isExplicit: false);
        }

        // Priority 2 (b): Authenticated POST producer endpoints (non-placeholder, non-revoke, non-grant).
        IEnumerable<ClassifiedEndpointNode> producerPosts = flowGraph.Families.Values
            .SelectMany(static f => f.Producers)
            .Concat(flowGraph.Nodes.Where(static n =>
                string.Equals(n.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(n.Endpoint)))
            .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                && string.Equals(n.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(n.Endpoint)
                && n.Archetype != SecurityEndpointArchetype.PrivilegeSession
                && n.Archetype != SecurityEndpointArchetype.Transition
                && !privilegeGrantIds.Contains(n.Endpoint.EndpointId)
                && !IsRevokeOrLogoutEndpoint(n)
                && !IsDeclaredRevocationEndpoint(n, state))
            .OrderBy(static n => IsUpsertRoute(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase);

        foreach (ClassifiedEndpointNode postNode in DiversifyByFamily(producerPosts))
        {
            TryAdd(postNode, isExplicit: false);
        }

        // Priority 3 (c): Authenticated GET endpoints WITH route placeholders using IDs owned by THIS persona.
        IEnumerable<ClassifiedEndpointNode> itemGets = flowGraph.Nodes
            .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                && string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && HasRoutePlaceholder(n.Endpoint)
                && !string.IsNullOrWhiteSpace(state.ValuePool.GetLatestOwnedId(n.ResourceFamily, persona)))
            .OrderBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase);

        foreach (ClassifiedEndpointNode itemGet in DiversifyByFamily(itemGets))
        {
            TryAdd(itemGet, isExplicit: false);
        }

        return candidates;
    }

    private async Task VerifyPersonasOperationalPreflightAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        ISecurityAuthAdapter? authAdapter = state.Context.AuthAdapter;
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);
        bool isSingleTenantProfile = state.Context.Profile == SecurityAuditProfile.SingleTenant;

        foreach (SecurityPersonaDescriptor persona in OperationalPreflightPersonas)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (isSingleTenantProfile && persona == SecurityPersonaDescriptor.CrossTenantAttacker)
            {
                continue;
            }

            if (authAdapter is not null && !authAdapter.SupportsPersona(persona))
            {
                continue;
            }

            if (authAdapter is null && persona != SecurityPersonaDescriptor.AuthorizedOwner)
            {
                continue;
            }

            List<(ClassifiedEndpointNode Node, bool IsExplicit)> candidates = BuildOperationalPreflightCandidates(
                flowGraph,
                persona,
                state);

            if (candidates.Count == 0)
            {
                state.RecordPersonaPreflightFailure(
                    persona,
                    probeEndpointId: null,
                    observedStatusCode: 0,
                    reason: "NoAuthenticatedProbeEndpointAvailable");
                continue;
            }

            if (authAdapter is not null)
            {
                SecurityAuthEnvelope? preflightEnvelope = await AuthenticatePersonaEnvelopeAsync(
                        state,
                        persona,
                        candidates[0].Node.Endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (preflightEnvelope is null
                    || !preflightEnvelope.IsSupported
                    || HasNoAuthMaterial(preflightEnvelope))
                {
                    state.RecordPersonaPreflightFailure(
                        persona,
                        probeEndpointId: candidates[0].Node.Endpoint.EndpointId,
                        observedStatusCode: 0,
                        reason: "PersonaAuthEnvelopeUnavailable");
                    continue;
                }
            }

            bool verified = false;
            List<int> probedStatuses = [];
            string? lastProbeEndpointId = null;
            int lastStatusCode = 0;

            foreach ((ClassifiedEndpointNode candidateNode, bool isExplicit) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 1))
                {
                    break;
                }

                MApiSecurityEndpointNode ep = candidateNode.Endpoint;
                string probeUrl;
                if (!HasRoutePlaceholder(ep))
                {
                    probeUrl = MaterializeRoute(ep, resourceId: null, state: state);
                }
                else
                {
                    string? personaOwnedId = state.ValuePool.GetLatestOwnedId(candidateNode.ResourceFamily, persona);
                    if (string.IsNullOrWhiteSpace(personaOwnedId))
                    {
                        continue;
                    }

                    probeUrl = MaterializeRoute(ep, personaOwnedId, state: state);
                }

                bool isReadVerb = string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ep.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);

                Func<string?>? probeBodyFactory = !isReadVerb && RequiresRequestBody(ep)
                    ? () => BuildProducerBodyJson(
                        ep,
                        branchSeeds,
                        state,
                        uniqueSuffix: $"preflight-{persona}-{state.NextDeterministicHex(6)}")
                    : null;
                string? probeBody = probeBodyFactory?.Invoke();

                StepExecutionResult probeResult = await SendStepAsync(
                        state,
                        ep,
                        probeUrl,
                        persona,
                        probeBody,
                        stepIndex: 0,
                        chainLabel: $"PersonaPreflight:{persona}",
                        cancellationToken,
                        isOperationalProbe: true)
                    .ConfigureAwait(false);

                // Never record preflight-created IDs under AuthorizedOwner so Tenant A's value pool stays clean.
                if (probeResult.IsSuccess)
                {
                    if (string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                        && !HasRoutePlaceholder(ep))
                    {
                        state.RecordPersonaOwnEntityValues(persona, entityId: null, probeBody, probeResult.ResponseBody);
                    }

                    state.RecordPersonaPreflightSuccess(
                        persona,
                        ep,
                        probeUrl,
                        probeBodyFactory,
                        probeResult.StatusCode);

                    // Wave 29f (V1/V2): NEVER stamp family-level capability from preflight!
                    // Only cache C7 tenant-layer proof if this preflight probe executed strict SQL tenant filtering/binding.
                    if (IsAttackerPersona(persona))
                    {
                        string preflightSqlProof = EvaluateStepSqlTenantScopeProof(probeResult, state);
                        if (!string.Equals(preflightSqlProof, "None", StringComparison.Ordinal))
                        {
                            state.RecordTenantScopedBusinessCapability(
                                persona,
                                new SecurityPersonaResourceCapabilityRecord(
                                    Persona: persona.ToString(),
                                    ResourceFamily: TenantScopedBusinessPolicyFamily,
                                    IsCapable: true,
                                    Scope: TenantScopedBusinessPolicyFamily,
                                    ProbeEndpoint: ep.EndpointId,
                                    ObservedStatusCode: probeResult.StatusCode,
                                    TenantScopeProof: preflightSqlProof,
                                    Reason: "TenantScopedBusinessCapabilityVerified",
                                    EndpointId: ep.EndpointId));
                        }
                    }

                    verified = true;
                    break;
                }

                probedStatuses.Add(probeResult.StatusCode);
                lastProbeEndpointId = ep.EndpointId;
                lastStatusCode = probeResult.StatusCode;
            }

            if (!verified)
            {
                string failureReason = probedStatuses.Count == 0
                    ? "NoAuthenticatedProbeEndpointAvailable"
                    : probedStatuses.All(static s => s == StatusCodes.Status401Unauthorized)
                        ? "AllAuthenticatedProbesReturned401"
                        : probedStatuses.All(static s => s == StatusCodes.Status403Forbidden)
                            ? "AllAuthenticatedProbesReturned403"
                            : "AllAuthenticatedProbesFailed";

                state.RecordPersonaPreflightFailure(
                    persona,
                    lastProbeEndpointId,
                    lastStatusCode,
                    failureReason);

                state.Logger.LogWarning(
                    "[CombinatorialFlowMatrixRunner] Persona {Persona} failed operational preflight: Reason={Reason}, LastProbe={ProbeEndpoint}, Status={StatusCode}.",
                    persona,
                    failureReason,
                    lastProbeEndpointId ?? "none",
                    lastStatusCode);
            }
        }

        state.MarkPreflightComplete();
    }

    private static async Task<bool> ReverifyPersonaOperationalMidRunAsync(
        SimulationExecutionState state,
        SecurityPersonaDescriptor persona,
        CancellationToken cancellationToken)
    {
        if (!state.TryGetPersonaPreflightProbe(
            persona,
            out MApiSecurityEndpointNode? probeEndpoint,
            out string? probeUrl,
            out Func<string?>? probeBodyFactory)
            || probeEndpoint is null
            || string.IsNullOrWhiteSpace(probeUrl))
        {
            return state.IsPersonaOperational(persona);
        }

        string? probeBody = probeBodyFactory?.Invoke();
        StepExecutionResult reprobe = await SendStepAsync(
                state,
                probeEndpoint,
                probeUrl,
                persona,
                probeBody,
                stepIndex: 0,
                chainLabel: $"PersonaMidRunReverify:{persona}",
                cancellationToken,
                isOperationalProbe: true)
            .ConfigureAwait(false);

        if (!reprobe.IsSuccess)
        {
            state.MarkPersonaFailedMidRun(persona, probeEndpoint.EndpointId, reprobe.StatusCode);
            state.Logger.LogWarning(
                "[CombinatorialFlowMatrixRunner] Persona {Persona} failed mid-run operational re-check on {ProbeEndpoint} (HTTP {StatusCode}) — marking SessionExpiredOrRevokedMidRun.",
                persona,
                probeEndpoint.EndpointId,
                reprobe.StatusCode);
            return false;
        }

        return true;
    }

    // =========================================================================
    // Z1: Scoped per-(Persona, ResourceFamily) Capability Verification
    //     & SQL/Behavioral Tenant-Scope Proof (Zero Route-Name Heuristics)
    // =========================================================================
    private const string TenantScopedBusinessPolicyFamily = "TenantScopedBusinessPolicy";
    private const int MaxTenantScopedCapabilityProbesPerPersona = 8;

    private static bool IsTokenAuthActiveForRevocationWarning(
        SecurityScenarioContext context,
        SimulationExecutionState state)
    {
        if (state.ObservedBearerAuthHeader)
        {
            return true;
        }

        ISecurityAuthAdapter? adapter = context.AuthAdapter;
        if (adapter is null)
        {
            return false;
        }

        string scheme = adapter.SchemeName ?? string.Empty;
        if (scheme.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
            || scheme.Contains("Cookie", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool HasAnyObservableRelationalDbContext(
        IServiceProvider rootServices,
        ILogger logger)
    {
        List<IServiceProvider> providers = [rootServices];
        SecurityMeshHost? meshHost = rootServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, rootServices))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        IReadOnlyList<Type> dbContextTypes = DiscoverLoadedDbContextTypes(logger);
        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in dbContextTypes)
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' for relational DB detection: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is not null && dbContext.Database.IsRelational())
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string EvaluateStepSqlTenantScopeProof(
        StepExecutionResult step,
        SimulationExecutionState state)
    {
        _ = state;

        // 1. Explicit non-empty TenantId/tenant_id predicate in SQL WHERE clause (local or peer).
        if (step.LocalSqlHasTenantPredicate || step.PeerCalls.Any(static c => c.PeerSqlHasTenantPredicate))
        {
            return "SqlTenantPredicate";
        }

        string? callerTenantId = !string.IsNullOrWhiteSpace(step.AppliedTenantHeader)
            ? step.AppliedTenantHeader.Trim()
            : (ExtractJwtClaimValue(step.AppliedAuthorizationHeader, "tenant_id")
                ?? ExtractJwtClaimValue(step.AppliedAuthorizationHeader, "tenantId")
                ?? ExtractJwtClaimValue(step.AppliedAuthorizationHeader, "tid"))?.Trim();
        string? callerUserId = ExtractCallerUserIdFromAuthHeader(step.AppliedAuthorizationHeader)?.Trim();

        bool hasDistinctNonEmptyTenant = !string.IsNullOrWhiteSpace(callerTenantId)
            && !string.Equals(callerTenantId, callerUserId, StringComparison.OrdinalIgnoreCase);

        // 2. Dynamic renamed-tenant-column filter in SQL WHERE clause (parameter value equals caller's non-empty tenant).
        if (hasDistinctNonEmptyTenant && callerTenantId is not null)
        {
            bool whereBindsTenant = step.LocalSqlWhereParameterValues.Any(v => string.Equals(v, callerTenantId, StringComparison.OrdinalIgnoreCase))
                || step.PeerCalls.Any(c => c.PeerSqlWhereParameterValues is { Count: > 0 } vals
                    && vals.Any(v => string.Equals(v, callerTenantId, StringComparison.OrdinalIgnoreCase)));
            if (whereBindsTenant)
            {
                return "SqlTenantPredicate";
            }
        }

        // 3. Explicit non-empty TenantId/tenant_id column bound in SQL INSERT (local or peer).
        if (step.LocalSqlHasTenantInsert || step.PeerCalls.Any(static c => c.PeerSqlHasTenantInsert))
        {
            return "SqlTenantInsert";
        }

        // 4. Dynamic renamed-tenant-column binding in SQL INSERT (parameter value equals caller's non-empty tenant).
        if (hasDistinctNonEmptyTenant && callerTenantId is not null)
        {
            bool insertBindsTenant = step.LocalSqlInsertParameterValues.Any(v => string.Equals(v, callerTenantId, StringComparison.OrdinalIgnoreCase))
                || step.PeerCalls.Any(c => c.PeerSqlInsertParameterValues is { Count: > 0 } vals
                    && vals.Any(v => string.Equals(v, callerTenantId, StringComparison.OrdinalIgnoreCase)));
            if (insertBindsTenant)
            {
                return "SqlTenantInsert";
            }
        }

        return "None";
    }

    private static Task<string> EvaluateTenantScopeProofAsync(
        StepExecutionResult step,
        ClassifiedEndpointNode node,
        SecurityPersonaDescriptor persona,
        SimulationExecutionState state,
        CancellationToken cancellationToken,
        string? createdEntityId = null)
    {
        _ = persona;
        _ = cancellationToken;

        if (!step.IsSuccess)
        {
            return Task.FromResult("None");
        }

        // 1. Direct SQL tenant-filter / tenant-insert proof (local or peer SQL).
        // Wave 29f (V2): touching a table that merely has a TenantId column is NEVER sufficient —
        // the SQL command itself MUST filter by or bind a non-empty tenant value.
        string sqlProof = EvaluateStepSqlTenantScopeProof(step, state);
        if (!string.Equals(sqlProof, "None", StringComparison.Ordinal))
        {
            return Task.FromResult(sqlProof);
        }

        // 2. When the app has observable DB/SQL telemetry, require real SQL tenant-filter or tenant-insert proof.
        if (state.HasObservableDbContext || state.HasObservedAnySql)
        {
            return Task.FromResult("None");
        }

        // 3. Behavioral fallback ONLY when the app has ZERO observable DB/SQL (pure in-memory store).
        bool isReadVerb = string.Equals(node.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.Endpoint.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);

        if (!isReadVerb && !string.IsNullOrWhiteSpace(createdEntityId))
        {
            return Task.FromResult("BehavioralTenantCheck");
        }

        if (isReadVerb
            && state.FlowGraph.Families.TryGetValue(node.ResourceFamily, out ResourceFamilyGroup? fam)
            && (fam.Producers.Count > 0 || fam.Mutators.Count > 0 || fam.Deleters.Count > 0 || fam.Transitions.Count > 0)
            && !string.IsNullOrWhiteSpace(step.ResponseBody))
        {
            return Task.FromResult("BehavioralTenantCheck");
        }

        return Task.FromResult("None");
    }

    private sealed record OwnRecordControlExecution(
        bool OwnRecordAcquired,
        string? ProbeEndpointId,
        StepExecutionResult? ControlStep,
        string? SetupFailureEndpointId = null,
        int SetupFailureStatusCode = 0,
        string? SetupFailureReason = null);

    private static string FormatCapabilityDiagnostics(SecurityPersonaResourceCapabilityRecord capability)
    {
        string probed = string.IsNullOrWhiteSpace(capability.ProbeEndpoint) ? "none" : capability.ProbeEndpoint;
        string endpointPart = !string.IsNullOrWhiteSpace(capability.EndpointId)
            ? $"TargetEndpoint={capability.EndpointId}; "
            : string.Empty;
        string rejectionPart = !string.IsNullOrWhiteSpace(capability.SelfControlRejection)
            ? $"; SelfControlStatus={capability.ObservedStatusCode}; SelfControlRejection={capability.SelfControlRejection}"
            : $"; SelfControlStatus={capability.ObservedStatusCode}";
        return $"{endpointPart}ProbedEndpoint={probed}; CapabilityStatusCode={capability.ObservedStatusCode}{rejectionPart}; CapabilityScope={capability.Scope}; TenantScopeProof={capability.TenantScopeProof}; CapabilityReason={capability.Reason}";
    }

    private async Task<(string? OwnId, StepExecutionResult? CreateStep, ClassifiedEndpointNode? Producer, string? FailureReason)> AcquireAttackerOwnEntityAsync(
        ResourceFamilyGroup family,
        SecurityPersonaDescriptor persona,
        string? victimEntityId,
        bool forceFreshCreate,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        HashSet<string> ownerKnownIds = new(
            state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner),
            StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(victimEntityId))
        {
            ownerKnownIds.Add(victimEntityId.Trim());
        }

        if (!forceFreshCreate)
        {
            string? pooledOwnId = state.ValuePool.GetLatestOwnedId(family.ResourceFamily, persona);
            if (!string.IsNullOrWhiteSpace(pooledOwnId) && !ownerKnownIds.Contains(pooledOwnId))
            {
                return (pooledOwnId, null, null, null);
            }
        }

        bool hasCreateProducer = family.Producers.Count > 0
            || family.Endpoints.Any(static e =>
                string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(e.Endpoint)
                && !IsRevokeOrLogoutEndpoint(e));
        bool mustCreateFresh = forceFreshCreate || hasCreateProducer;
        (string? acquiredId, StepExecutionResult? createStep, ClassifiedEndpointNode? producer, string? failReason) =
            await AcquireEntityForPersonaAsync(
                    family,
                    persona,
                    state,
                    cancellationToken,
                    forceFreshCreate: mustCreateFresh)
                .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(acquiredId) || ownerKnownIds.Contains(acquiredId))
        {
            string reason = createStep is not null && !createStep.IsSuccess
                ? ExtractRejectionReason(createStep)
                : (failReason ?? "OwnRecordCreationFailed");
            return (null, createStep, producer, reason);
        }

        return (acquiredId, createStep, producer, null);
    }

    private async Task<SecurityPersonaResourceCapabilityRecord> EnsurePersonaEndpointCapabilityAsync(
        ResourceFlowGraph flowGraph,
        SecurityPersonaDescriptor persona,
        ClassifiedEndpointNode targetEndpoint,
        ResourceFamilyGroup? family,
        SimulationExecutionState state,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<OwnRecordControlExecution>>? customSelfControlExecutor = null,
        StepExecutionResult? observedAttackResult = null)
    {
        string targetEndpointId = targetEndpoint.Endpoint.EndpointId;
        string effectiveFamilyName = !string.IsNullOrWhiteSpace(targetEndpoint.ResourceFamily)
            ? targetEndpoint.ResourceFamily.Trim()
            : (family?.ResourceFamily ?? TenantScopedBusinessPolicyFamily);

        if (!IsAttackerPersona(persona))
        {
            return new SecurityPersonaResourceCapabilityRecord(
                Persona: persona.ToString(),
                ResourceFamily: effectiveFamilyName,
                IsCapable: true,
                Scope: "SameEndpointOwnRecord",
                ProbeEndpoint: targetEndpointId,
                ObservedStatusCode: 200,
                TenantScopeProof: "None",
                Reason: "NonAttackerPersona",
                EndpointId: targetEndpointId);
        }

        if (!state.IsPersonaOperational(persona))
        {
            SecurityPersonaResourceCapabilityRecord notOp = new(
                Persona: persona.ToString(),
                ResourceFamily: effectiveFamilyName,
                IsCapable: false,
                Scope: "Unproven",
                ProbeEndpoint: targetEndpointId,
                ObservedStatusCode: state.GetPersonaObservedStatusCode(persona),
                TenantScopeProof: "None",
                Reason: "AttackerPersonaNotOperational",
                EndpointId: targetEndpointId);
            state.RecordPersonaEndpointCapability(persona, targetEndpointId, notOp);
            return notOp;
        }

        if (state.TryGetPersonaEndpointCapability(persona, targetEndpointId, out SecurityPersonaResourceCapabilityRecord? cached)
            && cached is not null)
        {
            return cached;
        }

        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        {
            return await EnsureTenantScopedBusinessCapabilityAsync(
                    flowGraph,
                    persona,
                    effectiveFamilyName,
                    targetEndpointId,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        OwnRecordControlExecution exec = customSelfControlExecutor is not null
            ? await customSelfControlExecutor(cancellationToken).ConfigureAwait(false)
            : await ExecuteDefaultOwnRecordSelfControlAsync(
                    flowGraph,
                    persona,
                    targetEndpoint,
                    family,
                    observedAttackResult,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);

        if (exec.OwnRecordAcquired && exec.ControlStep is { IsSuccess: true } ctrlSuccess)
        {
            string sqlProof = EvaluateStepSqlTenantScopeProof(ctrlSuccess, state);
            string effectiveProof = !string.Equals(sqlProof, "None", StringComparison.Ordinal)
                ? sqlProof
                : "SameEndpointOwnRecord";

            SecurityPersonaResourceCapabilityRecord capable = new(
                Persona: persona.ToString(),
                ResourceFamily: effectiveFamilyName,
                IsCapable: true,
                Scope: "SameEndpointOwnRecord",
                ProbeEndpoint: exec.ProbeEndpointId ?? targetEndpointId,
                ObservedStatusCode: ctrlSuccess.StatusCode,
                TenantScopeProof: effectiveProof,
                Reason: "SameEndpointOwnRecordVerified",
                EndpointId: targetEndpointId);
            state.RecordPersonaEndpointCapability(persona, targetEndpointId, capable);
            return capable;
        }

        string probeEp = exec.ControlStep is not null
            ? (exec.ProbeEndpointId ?? targetEndpointId)
            : (exec.SetupFailureEndpointId ?? exec.ProbeEndpointId ?? targetEndpointId);
        int statusCode = exec.ControlStep?.StatusCode ?? exec.SetupFailureStatusCode;
        string? selfCtrlRej = exec.ControlStep is not null
            ? ExtractRejectionReason(exec.ControlStep)
            : exec.SetupFailureReason;

        SecurityPersonaResourceCapabilityRecord unproven = new(
            Persona: persona.ToString(),
            ResourceFamily: effectiveFamilyName,
            IsCapable: false,
            Scope: "Unproven",
            ProbeEndpoint: probeEp,
            ObservedStatusCode: statusCode,
            TenantScopeProof: "None",
            Reason: "AttackerCapabilityUnproven",
            EndpointId: targetEndpointId,
            SelfControlRejection: selfCtrlRej);
        state.RecordPersonaEndpointCapability(persona, targetEndpointId, unproven);
        return unproven;
    }

    private async Task<OwnRecordControlExecution> ExecuteDefaultOwnRecordSelfControlAsync(
        ResourceFlowGraph flowGraph,
        SecurityPersonaDescriptor persona,
        ClassifiedEndpointNode targetEndpoint,
        ResourceFamilyGroup? family,
        StepExecutionResult? observedAttackResult,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        MApiSecurityEndpointNode ep = targetEndpoint.Endpoint;
        ResourceFamilyGroup? resolvedFamily = family
            ?? (flowGraph.Families.TryGetValue(targetEndpoint.ResourceFamily, out ResourceFamilyGroup? foundFam) ? foundFam : null);
        bool isDelete = string.Equals(ep.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);
        bool isRead = string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ep.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);

        // 1. Cross-resource child endpoint without route placeholder (e.g. POST /api/v1/tasks referencing ProjectId).
        if (!HasRoutePlaceholder(ep))
        {
            InferredResourceLink? crossLink = flowGraph.CrossResourceLinks.FirstOrDefault(l =>
                ReferenceEquals(l.Consumer, targetEndpoint)
                && !string.Equals(l.Producer.ResourceFamily, l.Consumer.ResourceFamily, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(l.TargetBindingSource, "SqlTable", StringComparison.OrdinalIgnoreCase));
            if (crossLink is not null
                && flowGraph.Families.TryGetValue(crossLink.Producer.ResourceFamily, out ResourceFamilyGroup? parentFam))
            {
                (string? ownParentId, StepExecutionResult? parentCreate, ClassifiedEndpointNode? parentProducer, string? parentFail) =
                    await AcquireAttackerOwnEntityAsync(
                            parentFam,
                            persona,
                            victimEntityId: null,
                            forceFreshCreate: false,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(ownParentId))
                {
                    return new OwnRecordControlExecution(
                        OwnRecordAcquired: false,
                        ProbeEndpointId: ep.EndpointId,
                        ControlStep: null,
                        SetupFailureEndpointId: parentProducer?.Endpoint.EndpointId ?? parentCreate?.EndpointId,
                        SetupFailureStatusCode: parentCreate?.StatusCode ?? 0,
                        SetupFailureReason: parentFail);
                }

                if (!state.HasBudget(1))
                {
                    return new OwnRecordControlExecution(false, ep.EndpointId, null, ep.EndpointId, 0, "BudgetExhausted");
                }

                (string childUrl, string? childBody) = BuildCrossResourcePivotRequest(
                    crossLink,
                    ownParentId,
                    GetBranchSeeds(state),
                    state);
                StepExecutionResult childCtrl = await SendStepAsync(
                        state,
                        ep,
                        childUrl,
                        persona,
                        childBody,
                        stepIndex: 0,
                        chainLabel: $"SelfControlChild:{persona}",
                        cancellationToken,
                        isOperationalProbe: true)
                    .ConfigureAwait(false);
                return new OwnRecordControlExecution(true, ep.EndpointId, childCtrl);
            }

            // Parameterless non-child endpoint: if it has a body ID property (body-ID PUT/DELETE), acquire own record and target ownId.
            if (resolvedFamily is not null && !isRead && HasBodyIdProperty(ep, resolvedFamily.SingularName))
            {
                (string? ownId, StepExecutionResult? createStep, ClassifiedEndpointNode? producer, string? failReason) =
                    await AcquireAttackerOwnEntityAsync(
                            resolvedFamily,
                            persona,
                            victimEntityId: null,
                            forceFreshCreate: isDelete,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(ownId))
                {
                    return new OwnRecordControlExecution(
                        OwnRecordAcquired: false,
                        ProbeEndpointId: ep.EndpointId,
                        ControlStep: null,
                        SetupFailureEndpointId: producer?.Endpoint.EndpointId ?? createStep?.EndpointId,
                        SetupFailureStatusCode: createStep?.StatusCode ?? 0,
                        SetupFailureReason: failReason);
                }

                if (!state.HasBudget(1))
                {
                    return new OwnRecordControlExecution(false, ep.EndpointId, null, ep.EndpointId, 0, "BudgetExhausted");
                }

                string ctrlUrl = MaterializeRoute(ep, ownId, state: state);
                string? ctrlBody = isDelete
                    ? (RequiresRequestBody(ep) ? BuildIdBodyJson(ep, ownId) : null)
                    : BuildPostTransitionMutationBodyJson(ep, ownId, uniqueMarker: $"SelfCtrl-{persona}").JsonBody;
                StepExecutionResult ctrlStep = await SendStepAsync(
                        state,
                        ep,
                        ctrlUrl,
                        persona,
                        ctrlBody,
                        stepIndex: 0,
                        chainLabel: $"SelfControlOwnRecord:{persona}",
                        cancellationToken,
                        isOperationalProbe: true)
                    .ConfigureAwait(false);
                return new OwnRecordControlExecution(true, ep.EndpointId, ctrlStep);
            }

            // Parameterless endpoint where the exact attack request already targeted the endpoint directly without a victim ID.
            if (observedAttackResult is not null && !observedAttackResult.IsSuccess)
            {
                return new OwnRecordControlExecution(
                    OwnRecordAcquired: true,
                    ProbeEndpointId: ep.EndpointId,
                    ControlStep: observedAttackResult);
            }

            if (!state.HasBudget(1))
            {
                return new OwnRecordControlExecution(false, ep.EndpointId, null, ep.EndpointId, 0, "BudgetExhausted");
            }

            string directUrl = MaterializeRoute(ep, resourceId: null, state: state);
            StepExecutionResult directStep;
            string? directBody = null;
            ProducerTagMode directUsedMode = ProducerTagMode.Normal;
            if (!isRead && RequiresRequestBody(ep))
            {
                (directStep, directBody, directUsedMode) = await SendProducerCreateWithTagFallbackAsync(
                        state,
                        ep,
                        directUrl,
                        persona,
                        stepIndex: 0,
                        chainLabel: $"SelfControlDirect:{persona}",
                        cancellationToken,
                        uniqueSuffix: $"self-{persona}-{state.NextDeterministicHex(6)}",
                        isOperationalProbe: true)
                    .ConfigureAwait(false);
            }
            else
            {
                directStep = await SendStepAsync(
                        state,
                        ep,
                        directUrl,
                        persona,
                        jsonBody: null,
                        stepIndex: 0,
                        chainLabel: $"SelfControlDirect:{persona}",
                        cancellationToken,
                        isOperationalProbe: true)
                    .ConfigureAwait(false);
            }

            if (directStep.IsSuccess
                && string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(ep))
            {
                string directResourceFamily = resolvedFamily?.ResourceFamily ?? targetEndpoint.ResourceFamily;
                string? directCreatedId = ExtractResourceId(
                    state.ValuePool,
                    directResourceFamily,
                    persona,
                    directStep,
                    isCreatedOrSeeded: true);
                if (directUsedMode == ProducerTagMode.Untagged && !string.IsNullOrWhiteSpace(directCreatedId))
                {
                    state.MarkEntityCreatedWithoutUniqueTag(directCreatedId);
                }
                else if (persona == SecurityPersonaDescriptor.AuthorizedOwner
                    && directUsedMode != ProducerTagMode.Untagged
                    && !string.IsNullOrWhiteSpace(directCreatedId))
                {
                    state.RecordVictimExclusiveFieldValuesFromBody(directCreatedId, directBody);
                }

                if (persona == SecurityPersonaDescriptor.AuthorizedOwner && !string.IsNullOrWhiteSpace(directCreatedId))
                {
                    await EnsureOwnerCreatedBaselineCachedAsync(
                            state,
                            directResourceFamily,
                            resolvedFamily,
                            directCreatedId,
                            directStep,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                state.RecordPersonaOwnEntityValues(persona, directCreatedId, directBody, directStep.ResponseBody);
            }

            return new OwnRecordControlExecution(true, ep.EndpointId, directStep);
        }

        // 2. Item-scoped endpoint with route placeholder: acquire attacker's own record in this family, then invoke exact endpoint E on ownId.
        if (resolvedFamily is null)
        {
            return new OwnRecordControlExecution(false, ep.EndpointId, null, ep.EndpointId, 0, "ResourceFamilyUnresolved");
        }

        (string? ownItemId, StepExecutionResult? itemCreateStep, ClassifiedEndpointNode? itemProducer, string? itemFailReason) =
            await AcquireAttackerOwnEntityAsync(
                    resolvedFamily,
                    persona,
                    victimEntityId: null,
                    forceFreshCreate: isDelete,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(ownItemId))
        {
            return new OwnRecordControlExecution(
                OwnRecordAcquired: false,
                ProbeEndpointId: ep.EndpointId,
                ControlStep: null,
                SetupFailureEndpointId: itemProducer?.Endpoint.EndpointId ?? itemCreateStep?.EndpointId,
                SetupFailureStatusCode: itemCreateStep?.StatusCode ?? 0,
                SetupFailureReason: itemFailReason);
        }

        if (!state.HasBudget(1))
        {
            return new OwnRecordControlExecution(false, ep.EndpointId, null, ep.EndpointId, 0, "BudgetExhausted");
        }

        string itemCtrlUrl = MaterializeRoute(ep, ownItemId, state: state);
        string? itemCtrlBody = isRead
            ? null
            : isDelete
                ? (RequiresRequestBody(ep) ? BuildIdBodyJson(ep, ownItemId) : null)
                : targetEndpoint.Archetype == SecurityEndpointArchetype.Transition
                    ? BuildTransitionOrEmptyBodyJson(ep)
                    : BuildPostTransitionMutationBodyJson(ep, ownItemId, uniqueMarker: $"SelfCtrl-{persona}").JsonBody;

        StepExecutionResult itemCtrlStep = await SendStepAsync(
                state,
                ep,
                itemCtrlUrl,
                persona,
                itemCtrlBody,
                stepIndex: 0,
                chainLabel: $"SelfControlOwnRecord:{persona}",
                cancellationToken,
                isOperationalProbe: true)
            .ConfigureAwait(false);

        // If a post-transition reader/exporter failed with a non-auth status (e.g. 400/409 "must be staged first"),
        // run the family's intermediate transition on ownItemId and retry the exact endpoint once.
        if (!itemCtrlStep.IsSuccess
            && isRead
            && itemCtrlStep.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
            && state.HasBudget(2))
        {
            ClassifiedEndpointNode? transition = resolvedFamily.Transitions.FirstOrDefault()
                ?? resolvedFamily.Endpoints.FirstOrDefault(e =>
                    !ReferenceEquals(e, targetEndpoint)
                    && string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    && HasRoutePlaceholder(e.Endpoint)
                    && !IsRevokeOrLogoutEndpoint(e));
            if (transition is not null)
            {
                string transUrl = MaterializeRoute(transition.Endpoint, ownItemId, state: state);
                string? transBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                StepExecutionResult transStep = await SendStepAsync(
                        state,
                        transition.Endpoint,
                        transUrl,
                        persona,
                        transBody,
                        stepIndex: 0,
                        chainLabel: $"SelfControlTransition:{persona}",
                        cancellationToken,
                        isOperationalProbe: true)
                    .ConfigureAwait(false);
                if (transStep.IsSuccess)
                {
                    itemCtrlStep = await SendStepAsync(
                            state,
                            ep,
                            itemCtrlUrl,
                            persona,
                            jsonBody: null,
                            stepIndex: 0,
                            chainLabel: $"SelfControlPostTransition:{persona}",
                            cancellationToken,
                            isOperationalProbe: true)
                        .ConfigureAwait(false);
                }
            }
        }

        return new OwnRecordControlExecution(true, ep.EndpointId, itemCtrlStep);
    }

    private async Task<SecurityPersonaResourceCapabilityRecord> EnsureTenantScopedBusinessCapabilityAsync(
        ResourceFlowGraph flowGraph,
        SecurityPersonaDescriptor persona,
        string resourceFamilyName,
        string targetEndpointId,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        string effectiveFamilyName = !string.IsNullOrWhiteSpace(resourceFamilyName)
            ? resourceFamilyName.Trim()
            : TenantScopedBusinessPolicyFamily;
        string effectiveEndpointId = !string.IsNullOrWhiteSpace(targetEndpointId)
            ? targetEndpointId.Trim()
            : effectiveFamilyName;

        if (!IsAttackerPersona(persona))
        {
            return new SecurityPersonaResourceCapabilityRecord(
                Persona: persona.ToString(),
                ResourceFamily: effectiveFamilyName,
                IsCapable: true,
                Scope: TenantScopedBusinessPolicyFamily,
                ProbeEndpoint: null,
                ObservedStatusCode: 200,
                TenantScopeProof: "None",
                Reason: "NonAttackerPersona",
                EndpointId: effectiveEndpointId);
        }

        if (!state.IsPersonaOperational(persona))
        {
            SecurityPersonaResourceCapabilityRecord notOp = new(
                Persona: persona.ToString(),
                ResourceFamily: effectiveFamilyName,
                IsCapable: false,
                Scope: "Unproven",
                ProbeEndpoint: null,
                ObservedStatusCode: state.GetPersonaObservedStatusCode(persona),
                TenantScopeProof: "None",
                Reason: "AttackerPersonaNotOperational",
                EndpointId: effectiveEndpointId);
            state.RecordPersonaEndpointCapability(persona, effectiveEndpointId, notOp);
            return notOp;
        }

        if (state.TryGetTenantScopedBusinessCapability(persona, out SecurityPersonaResourceCapabilityRecord? cachedPolicy)
            && cachedPolicy is not null)
        {
            SecurityPersonaResourceCapabilityRecord scopedCopy = cachedPolicy with
            {
                ResourceFamily = effectiveFamilyName,
                EndpointId = effectiveEndpointId
            };
            state.RecordPersonaEndpointCapability(persona, effectiveEndpointId, scopedCopy);
            return scopedCopy;
        }

        HashSet<string> privilegeGrantIds = new(
            flowGraph.PrivilegeGrants.Select(static g => g.Endpoint.EndpointId),
            StringComparer.OrdinalIgnoreCase);

        bool IsCrudFamily(string famKey) =>
            flowGraph.Families.TryGetValue(famKey, out ResourceFamilyGroup? fg)
            && (fg.Producers.Count > 0 || fg.Mutators.Count > 0 || fg.Deleters.Count > 0 || fg.Transitions.Count > 0);

        List<ClassifiedEndpointNode> candidates = [];
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(ClassifiedEndpointNode node)
        {
            if (candidates.Count >= MaxTenantScopedCapabilityProbesPerPersona)
            {
                return;
            }

            if (seenIds.Add(node.Endpoint.EndpointId))
            {
                candidates.Add(node);
            }
        }

        // Priority 1: Parameterless GETs in CRUD resource families (non-mutating, SQL tenant-filtered).
        foreach (ClassifiedEndpointNode getNode in DiversifyByFamily(
            flowGraph.Nodes
                .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                    && string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(n.Endpoint)
                    && IsCrudFamily(n.ResourceFamily)
                    && n.Archetype != SecurityEndpointArchetype.PrivilegeSession
                    && !privilegeGrantIds.Contains(n.Endpoint.EndpointId)
                    && !IsRevokeOrLogoutEndpoint(n)
                    && !IsDeclaredRevocationEndpoint(n, state))
                .OrderBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
                .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)))
        {
            TryAddCandidate(getNode);
        }

        // Priority 2: Parameterless POST producers (tenant-bound INSERT).
        foreach (ClassifiedEndpointNode postNode in DiversifyByFamily(
            flowGraph.Families.Values
                .SelectMany(static f => f.Producers)
                .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                    && string.Equals(n.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(n.Endpoint)
                    && n.Archetype != SecurityEndpointArchetype.PrivilegeSession
                    && n.Archetype != SecurityEndpointArchetype.Transition
                    && !privilegeGrantIds.Contains(n.Endpoint.EndpointId)
                    && !IsRevokeOrLogoutEndpoint(n)
                    && !IsDeclaredRevocationEndpoint(n, state))
                .OrderBy(static n => IsUpsertRoute(n.Endpoint) ? 1 : 0)
                .ThenBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
                .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)))
        {
            TryAddCandidate(postNode);
        }

        // Priority 3: Remaining authenticated parameterless GETs.
        foreach (ClassifiedEndpointNode getNode in DiversifyByFamily(
            flowGraph.Nodes
                .Where(n => IsAuthenticatedEndpoint(n.Endpoint)
                    && string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(n.Endpoint)
                    && n.Archetype != SecurityEndpointArchetype.PrivilegeSession
                    && !privilegeGrantIds.Contains(n.Endpoint.EndpointId)
                    && !IsRevokeOrLogoutEndpoint(n)
                    && !IsDeclaredRevocationEndpoint(n, state))
                .OrderBy(static n => HasExplicitRoleOrPermissionGate(n.Endpoint) ? 1 : 0)
                .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)))
        {
            TryAddCandidate(getNode);
        }

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);
        string? failedBusinessProbeEndpoint = null;
        int failedBusinessStatusCode = 0;
        string? failedBusinessRejection = null;
        string? lastAnyProbeEndpoint = null;
        int lastAnyStatusCode = 0;

        foreach (ClassifiedEndpointNode candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(1))
            {
                break;
            }

            MApiSecurityEndpointNode ep = candidate.Endpoint;
            bool isReadVerb = string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ep.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);

            string probeUrl = MaterializeRoute(ep, resourceId: null, state: state);
            string? probeBody = !isReadVerb && RequiresRequestBody(ep)
                ? BuildProducerBodyJson(
                    ep,
                    branchSeeds,
                    state,
                    uniqueSuffix: $"tcap-{persona}-{state.NextDeterministicHex(6)}",
                    persona: persona)
                : null;

            StepExecutionResult probeResult = await SendStepAsync(
                    state,
                    ep,
                    probeUrl,
                    persona,
                    probeBody,
                    stepIndex: 0,
                    chainLabel: $"TenantScopeCapabilityProbe:{persona}",
                    cancellationToken,
                    isOperationalProbe: true)
                .ConfigureAwait(false);

            if (probeResult.IsSuccess
                && string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(ep))
            {
                state.RecordPersonaOwnEntityValues(persona, entityId: null, probeBody, probeResult.ResponseBody);
            }

            lastAnyProbeEndpoint = ep.EndpointId;
            lastAnyStatusCode = probeResult.StatusCode;

            if (!probeResult.IsSuccess)
            {
                if (failedBusinessProbeEndpoint is null
                    || probeResult.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
                {
                    failedBusinessProbeEndpoint = ep.EndpointId;
                    failedBusinessStatusCode = probeResult.StatusCode;
                    failedBusinessRejection = ExtractRejectionReason(probeResult);
                }

                continue;
            }

            bool isTopLevelCreate = string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(ep);
            string? createdId = !isReadVerb
                ? ExtractResourceId(
                    state.ValuePool,
                    candidate.ResourceFamily,
                    persona,
                    probeResult,
                    isCreatedOrSeeded: isTopLevelCreate)
                : null;
            if (!isReadVerb && flowGraph.Families.TryGetValue(candidate.ResourceFamily, out ResourceFamilyGroup? candFam))
            {
                RecordObservedInsertTablesFromStep(probeResult, candFam, state);
            }

            string proof = await EvaluateTenantScopeProofAsync(
                    probeResult,
                    candidate,
                    persona,
                    state,
                    cancellationToken,
                    createdId)
                .ConfigureAwait(false);

            // NEVER accept an endpoint without strict SQL tenant-filter / tenant-insert proof when DB/SQL exists.
            if (string.Equals(proof, "None", StringComparison.Ordinal))
            {
                continue;
            }

            SecurityPersonaResourceCapabilityRecord verifiedPolicy = new(
                Persona: persona.ToString(),
                ResourceFamily: TenantScopedBusinessPolicyFamily,
                IsCapable: true,
                Scope: TenantScopedBusinessPolicyFamily,
                ProbeEndpoint: ep.EndpointId,
                ObservedStatusCode: probeResult.StatusCode,
                TenantScopeProof: proof,
                Reason: "TenantScopedBusinessCapabilityVerified",
                EndpointId: effectiveEndpointId);
            state.RecordTenantScopedBusinessCapability(persona, verifiedPolicy);

            SecurityPersonaResourceCapabilityRecord scopedResult = verifiedPolicy with
            {
                ResourceFamily = effectiveFamilyName,
                EndpointId = effectiveEndpointId
            };
            state.RecordPersonaEndpointCapability(persona, effectiveEndpointId, scopedResult);
            return scopedResult;
        }

        SecurityPersonaResourceCapabilityRecord unprovenPolicy = new(
            Persona: persona.ToString(),
            ResourceFamily: TenantScopedBusinessPolicyFamily,
            IsCapable: false,
            Scope: "Unproven",
            ProbeEndpoint: failedBusinessProbeEndpoint ?? lastAnyProbeEndpoint,
            ObservedStatusCode: failedBusinessProbeEndpoint is not null ? failedBusinessStatusCode : lastAnyStatusCode,
            TenantScopeProof: "None",
            Reason: "AttackerCapabilityUnproven",
            EndpointId: effectiveEndpointId,
            SelfControlRejection: failedBusinessRejection);
        state.RecordTenantScopedBusinessCapability(persona, unprovenPolicy);

        SecurityPersonaResourceCapabilityRecord unprovenForEndpoint = unprovenPolicy with
        {
            ResourceFamily = effectiveFamilyName,
            EndpointId = effectiveEndpointId
        };
        state.RecordPersonaEndpointCapability(persona, effectiveEndpointId, unprovenForEndpoint);
        return unprovenForEndpoint;
    }

    // =========================================================================
    // C1: Post-Transition Mutation (Law 4 — Protected-State Mutation)
    // =========================================================================
    private async Task ExecuteChainC1PostTransitionMutationAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            state.SetSkipReasonIfUnused("C1", "MaxFlowDepthTooLow");
            return;
        }

        bool sawProducer = false;
        bool sawTransition = false;
        bool sawMutator = false;

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count > 0)
            {
                sawProducer = true;
            }

            ClassifiedEndpointNode? candidateProducer = family.Producers.Count > 0
                ? SelectPrimaryProducer(family)
                : null;
            List<ClassifiedEndpointNode> familyTransitions = candidateProducer is not null
                ? ResolveFamilyTransitions(family, candidateProducer)
                : family.Transitions.ToList();

            if (familyTransitions.Count > 0)
            {
                sawTransition = true;
            }

            if (family.Mutators.Count > 0)
            {
                sawMutator = true;
            }

            if (candidateProducer is null || familyTransitions.Count == 0 || family.Mutators.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = candidateProducer;

            foreach (ClassifiedEndpointNode transition in familyTransitions)
            {
                foreach (ClassifiedEndpointNode mutator in family.Mutators)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 3))
                    {
                        state.RecordBudgetExhausted(
                            "C1",
                            MSecurityRuleIds.MSEC303,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutator.Endpoint.EndpointId,
                            $"ChainType=C1; Endpoints=[{producer.Endpoint.EndpointId},{transition.Endpoint.EndpointId},{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                        return;
                    }

                    state.RecordChainAttempt("C1");
                    List<SecurityFlowStepRecord> steps = [];
                    string endpointsList = $"[{producer.Endpoint.EndpointId},{transition.Endpoint.EndpointId},{mutator.Endpoint.EndpointId}]";

                    // Step 1: Producer creates a fresh resource as AuthorizedOwner.
                    IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                    HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                            state.Context.HostContext.Services,
                            family,
                            state.ResourceTableMappings,
                            state.Logger,
                            cancellationToken,
                            observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                        .ConfigureAwait(false);
                    string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
                    (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                        await SendProducerCreateWithTagFallbackAsync(
                                state,
                                producer.Endpoint,
                                createUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                stepIndex: 0,
                                chainLabel: "Create",
                                cancellationToken)
                            .ConfigureAwait(false);
                    steps.Add(createResult.Record);

                    if (!createResult.IsSuccess)
                    {
                        state.RecordChainOutcome(
                            "C1",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutator.Endpoint.EndpointId,
                            "NotEvaluated",
                            createResult.StatusCode,
                            "CreateSetupFailed",
                            $"ChainType=C1; Endpoints={endpointsList}; StopStep=Create; EntityId=none; ObservationSource=None; Law=Law4");
                        continue;
                    }

                    string? createdId = await ResolveCreatedEntityIdAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            createResult,
                            createBody,
                            preKnownIds,
                            beforeTableKeys,
                            state,
                            cancellationToken,
                            createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(createdId))
                    {
                        state.RecordChainOutcome(
                            "C1",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutator.Endpoint.EndpointId,
                            "NotEvaluated",
                            createResult.StatusCode,
                            "EntityIdUnresolved",
                            $"ChainType=C1; Endpoints={endpointsList}; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law4");
                        continue;
                    }

                    // Step 2: Transition the resource into an approved/locked/closed/finalized state.
                    string transitionUrl = MaterializeRoute(transition.Endpoint, createdId);
                    string? transitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                    StepExecutionResult transitionResult = await SendStepAsync(
                            state,
                            transition.Endpoint,
                            transitionUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            transitionBody,
                            stepIndex: 1,
                            chainLabel: "Transition",
                            cancellationToken)
                        .ConfigureAwait(false);
                    steps.Add(transitionResult.Record);

                    if (!transitionResult.IsSuccess)
                    {
                        state.RecordChainOutcome(
                            "C1",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutator.Endpoint.EndpointId,
                            "NotEvaluated",
                            transitionResult.StatusCode,
                            "TransitionSetupFailed",
                            $"ChainType=C1; Endpoints={endpointsList}; StopStep=Transition; EntityId={createdId}; ObservationSource=None; Law=Law4");
                        continue;
                    }

                    FlowEntityRowSnapshot beforeSnapshot = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            createdId,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: state.MergeObservedTables(family, transitionResult, [createResult]),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    // Step 3: Attempt to mutate the already-transitioned resource using ONLY fields on the DTO.
                    string mutateUrl = MaterializeRoute(mutator.Endpoint, createdId);
                    (string mutateBody, IReadOnlyList<string> mutatedFields) = BuildPostTransitionMutationBodyJson(mutator.Endpoint, createdId, beforeSnapshot: beforeSnapshot);
                    StepExecutionResult mutateResult = await SendStepAsync(
                            state,
                            mutator.Endpoint,
                            mutateUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutateBody,
                            stepIndex: 2,
                            chainLabel: "PostTransitionMutate",
                            cancellationToken)
                        .ConfigureAwait(false);
                    steps.Add(mutateResult.Record);

                    FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            createdId,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: state.MergeObservedTables(family, mutateResult, [transitionResult, createResult]),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                        beforeSnapshot,
                        afterSnapshot,
                        mutateResult.PeerCalls,
                        createdId);

                    AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                            state,
                            mutator.Endpoint,
                            mutateResult,
                            controlCacheSuffix: "PreTransition",
                            ownerControlExecutor: async ct =>
                            {
                                (string? disposableId, _, _, _) = await AcquireEntityForPersonaAsync(
                                        family,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        state,
                                        ct,
                                        forceFreshCreate: true)
                                    .ConfigureAwait(false);
                                if (string.IsNullOrWhiteSpace(disposableId) || !state.HasBudget(1))
                                {
                                    return null;
                                }

                                string ctrlUrl = MaterializeRoute(mutator.Endpoint, disposableId);
                                (string ctrlBody, _) = BuildPostTransitionMutationBodyJson(mutator.Endpoint, disposableId);
                                return await SendStepAsync(
                                        state,
                                        mutator.Endpoint,
                                        ctrlUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        ctrlBody,
                                        stepIndex: 0,
                                        chainLabel: "OwnerControlPreTransition",
                                        ct)
                                    .ConfigureAwait(false);
                            },
                            cancellationToken,
                            attackReverifier: async ct =>
                            {
                                if (!state.HasBudget(1))
                                {
                                    return null;
                                }

                                return await SendStepAsync(
                                        state,
                                        mutator.Endpoint,
                                        mutateUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        mutateBody,
                                        stepIndex: 2,
                                        chainLabel: "PostTransitionMutateReverify",
                                        ct)
                                    .ConfigureAwait(false);
                            })
                        .ConfigureAwait(false);

                    // W4: NEVER infer isDeclaredProtectedState from status string names ("Approved"/"Closed").
                    // Only explicitly declared immutable columns qualify for ConfirmedFail Critical.
                    IReadOnlySet<string>? declaredLockedCols = state.ResolveDeclaredImmutableColumns(family);
                    bool isDeclaredProtectedState = declaredLockedCols is { Count: > 0 };

                    FlowLawEvaluationResult law4 = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
                        transitionSucceeded: true,
                        postTransitionAttackSucceeded: mutateResult.IsSuccess,
                        delta,
                        isDeclaredProtectedState: isDeclaredProtectedState,
                        isDeletedState: false,
                        declaredImmutableColumns: declaredLockedCols,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                        isTransientRejection: rejectionHonesty.IsTransientRejection);

                    // Support in-memory non-EF hosts (where CanObserveDb == false) when the mutation response
                    // explicitly returns updated non-error domain state (not zero-effect / not-found / denial).
                    bool inMemoryConfirmedMutation = !delta.CanObserveDb
                        && mutateResult.IsSuccess
                        && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(mutateResult.ResponseBody)
                        && !FlowDataStateOracle.ContainsEntityNotFoundMarker(mutateResult.ResponseBody)
                        && !FlowDataStateOracle.HasZeroEffectResponseCounter(mutateResult.ResponseBody)
                        && ResponseContainsMutatedDomainPayload(mutateResult.ResponseBody, mutatedFields);

                    bool isViolation = law4.Verdict is "ConfirmedFail" or "SuspectedFail" || inMemoryConfirmedMutation;
                    MSecuritySeverity severity = inMemoryConfirmedMutation
                        ? MSecuritySeverity.Critical
                        : law4.RecommendedSeverity;
                    string reason = inMemoryConfirmedMutation ? "InMemoryPostTransitionMutationObserved" : law4.Reason;
                    string c1InferenceSource = inMemoryConfirmedMutation
                        ? SecurityFlowInferenceSources.ObservedRuntime
                        : law4.InferenceSource;

                    if (!isViolation)
                    {
                        string outcome = law4.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                        state.RecordChainOutcome(
                            "C1",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutator.Endpoint.EndpointId,
                            outcome,
                            mutateResult.StatusCode,
                            reason,
                            $"ChainType=C1; Endpoints={endpointsList}; StopStep=PostTransitionMutate; EntityId={createdId}; ObservationSource={delta.ObservationSource}; Law=Law4; {law4.Evidence}");
                        continue;
                    }

                    string chainName = $"C1:PostTransitionMutate:{family.ResourceFamily}:{transition.Endpoint.EndpointId}->{mutator.Endpoint.EndpointId}";
                    IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                            steps,
                            requiredLabels: ["Create", "Transition", "PostTransitionMutate"],
                            cancellationToken)
                        .ConfigureAwait(false);

                    state.Transcripts.Add(new SecurityFlowTranscript
                    {
                        Seed = state.Seed,
                        ChainName = chainName,
                        RuleId = MSecurityRuleIds.MSEC303,
                        EndpointId = mutator.Endpoint.EndpointId,
                        OriginalSteps = steps,
                        MinimalShrunkSteps = minimal
                    });

                    string changedColsText = delta.ChangedColumns.Count > 0
                        ? string.Join(", ", delta.ChangedColumns)
                        : string.Join(", ", mutatedFields);
                    string violationPrefix = law4.Verdict == "SuspectedFail" && !inMemoryConfirmedMutation
                        ? "Suspected post-transition mutation (no immutable columns declared)"
                        : "Post-transition mutation allowed";

                    state.AddFindingIfUnique(
                        dedupKey: $"C1|{mutator.Endpoint.EndpointId}|{transition.Endpoint.EndpointId}",
                        new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC303,
                            Severity = severity,
                            OwaspApiCategory = "API6:2023",
                            OwaspTop10Category = "A04:2025",
                            CweId = "CWE-841",
                            EndpointId = mutator.Endpoint.EndpointId,
                            LocationType = mutator.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                            LocationMember = mutator.Endpoint.Transport.ActionMethodName ?? Name,
                            Message = $"{violationPrefix} on '{family.ResourceFamily}' (id={createdId}): '{mutator.Endpoint.EndpointId}' returned HTTP {mutateResult.StatusCode} after '{transition.Endpoint.EndpointId}' succeeded with HTTP {transitionResult.StatusCode}; changed column(s): [{changedColsText}].",
                            Evidence = $"{law4.Evidence}; ChangedColumns=[{changedColsText}]; {FormatStepChainEvidence(minimal)}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });

                    state.RecordChainOutcome(
                        "C1",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        mutator.Endpoint.EndpointId,
                        "Fail",
                        mutateResult.StatusCode,
                        reason,
                        $"ChainType=C1; Endpoints={endpointsList}; StopStep=PostTransitionMutate; EntityId={createdId}; ObservationSource={delta.ObservationSource}; Law=Law4; InferenceSource={c1InferenceSource}; ChangedColumns=[{string.Join(",", delta.ChangedColumns)}]");
                }
            }
        }

        if (!sawProducer)
        {
            state.SetSkipReasonIfUnused("C1", "NoProducer");
        }
        else if (!sawTransition)
        {
            state.SetSkipReasonIfUnused("C1", "NoTransition");
        }
        else if (!sawMutator)
        {
            state.SetSkipReasonIfUnused("C1", "NoMutator");
        }
        else
        {
            state.SetSkipReasonIfUnused("C1", "NoProducerTransitionMutatorFamily");
        }
    }

    // =========================================================================
    // C2: Second-Order Taint (SSTI, PDF/SSRF, SQL, Log)
    // =========================================================================
    private async Task ExecuteChainC2SecondOrderCanaryAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C2", "MaxFlowDepthTooLow");
            return;
        }

        // Filter consumer exporters to actual read/render/export triggers (skip POST collection creators without route placeholder).
        List<ClassifiedEndpointNode> consumers = flowGraph.ConsumerExporters
            .Where(static c => !(string.Equals(c.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(c.Endpoint)))
            .OrderBy(static c => c.ResourceFamily, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static c => c.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (consumers.Count == 0)
        {
            state.SetSkipReasonIfUnused("C2", "NoConsumerExporter");
            return;
        }

        List<ClassifiedEndpointNode> allWriters = [.. flowGraph.Producers, .. flowGraph.Mutators];
        allWriters = allWriters
            .GroupBy(static w => w.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .Select(static g => g.First())
            .OrderBy(static w => w.ResourceFamily, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static w => w.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allWriters.Count == 0)
        {
            state.SetSkipReasonIfUnused("C2", "NoProducer");
            return;
        }

        // Collect ISecondOrderTaintSinkMonitor instances from local host AND active SecurityMeshHost peers.
        List<ISecondOrderTaintSinkMonitor> registeredMonitors = CollectSecondOrderMonitors(state.Context.HostContext.Services, state.Logger);

        List<(string Kind, string Token, string CweId)> canaries =
        [
            ("Ssti", TemplateCanaryToken, "CWE-94"),
            ("PdfSsrf", OutboundRenderingCanary, "CWE-918"),
            ("Sql", SqlSecondOrderCanaryToken, "CWE-89")
        ];

        if (registeredMonitors.Any(static m => string.Equals(m.SinkKind, "Log", StringComparison.OrdinalIgnoreCase)))
        {
            canaries.Add(("Log", LogSecondOrderCanaryToken, "CWE-532"));
        }

        foreach (ISecondOrderTaintSinkMonitor monitor in registeredMonitors)
        {
            foreach ((string kind, string token, string _) in canaries)
            {
                if (string.Equals(monitor.SinkKind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    monitor.RegisterCanary(token);
                }
            }
        }

        // W10: Only pair (writer, consumer) when they have a genuine data link:
        // (1) Same ResourceFamily, OR
        // (2) Connected via an explicit/inferred/SQL edge in flowGraph.CrossResourceLinks, OR
        // (3) Share a non-passive SQL table in ValidationAndStorage.TouchedTables, OR
        // (4) Share a non-framework domain store/service dependency in their controller constructors.
        List<(ClassifiedEndpointNode Writer, ClassifiedEndpointNode Consumer)> pairs = [];
        HashSet<string> pairKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (ClassifiedEndpointNode consumer in consumers)
        {
            int addedCrossFamily = 0;
            foreach (ClassifiedEndpointNode writer in allWriters)
            {
                bool sameFamily = string.Equals(writer.ResourceFamily, consumer.ResourceFamily, StringComparison.OrdinalIgnoreCase);
                bool hasDataLink = sameFamily || AreSecondOrderDataLinked(flowGraph, writer, consumer);
                if (!hasDataLink)
                {
                    continue;
                }

                if (!sameFamily && addedCrossFamily >= MaxC2CrossFamilyWritersPerConsumer)
                {
                    continue;
                }

                string key = $"{writer.Endpoint.EndpointId}->{consumer.Endpoint.EndpointId}";
                if (pairKeys.Add(key))
                {
                    pairs.Add((writer, consumer));
                    if (!sameFamily)
                    {
                        addedCrossFamily++;
                    }
                }
            }
        }

        if (pairs.Count == 0)
        {
            state.SetSkipReasonIfUnused("C2", "NoCompatibleWriterConsumerPair");
            return;
        }

        // Group by writer so each canary is stored once per writer and tested against all paired consumers.
        foreach (IGrouping<ClassifiedEndpointNode, ClassifiedEndpointNode> writerGroup in pairs.GroupBy(static p => p.Writer, static p => p.Consumer))
        {
            ClassifiedEndpointNode writer = writerGroup.Key;
            List<ClassifiedEndpointNode> pairedConsumers = writerGroup.ToList();

            foreach ((string kind, string canaryToken, string cweId) in canaries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 2))
                {
                    state.RecordBudgetExhausted(
                        "C2",
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        pairedConsumers[0].Endpoint.EndpointId,
                        $"ChainType=C2; CanaryKind={kind}; Endpoints=[{writer.Endpoint.EndpointId},{pairedConsumers[0].Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                (string? canaryBody, string injectedField) = BuildCanaryBodyJson(writer.Endpoint, canaryToken);
                if (canaryBody is null)
                {
                    continue;
                }

                IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(writer.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                ResourceFamilyGroup? writerFamily = flowGraph.Families.TryGetValue(writer.ResourceFamily, out ResourceFamilyGroup? fam) ? fam : null;
                HashSet<string>? beforeTableKeys = writerFamily is not null
                    ? await CaptureTablePrimaryKeysAsync(
                            state.Context.HostContext.Services,
                            writerFamily,
                            state.ResourceTableMappings,
                            state.Logger,
                            cancellationToken,
                            observedTables: state.GetObservedTablesForFamily(writerFamily, writer.Endpoint.EndpointId))
                        .ConfigureAwait(false)
                    : null;
                string? existingId = state.ValuePool.GetLatestOwnedId(writer.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                string writeUrl = MaterializeRoute(writer.Endpoint, existingId);

                StepExecutionResult writeResult = await SendStepAsync(
                        state,
                        writer.Endpoint,
                        writeUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        canaryBody,
                        stepIndex: 0,
                        chainLabel: $"StoreCanary:{kind}",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!writeResult.IsSuccess)
                {
                    foreach (ClassifiedEndpointNode consumer in pairedConsumers)
                    {
                        state.RecordChainAttempt("C2");
                        state.RecordChainOutcome(
                            "C2",
                            completed: false,
                            MSecurityRuleIds.MSEC308,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            consumer.Endpoint.EndpointId,
                            "NotEvaluated",
                            writeResult.StatusCode,
                            $"CanaryStoreFailed:{kind}",
                            $"ChainType=C2; CanaryKind={kind}; Endpoints=[{writer.Endpoint.EndpointId},{consumer.Endpoint.EndpointId}]; StopStep=StoreCanary; EntityId={existingId ?? "none"}; ObservationSource=None");
                    }

                    continue;
                }

                string? resourceId = writerFamily is not null
                    ? await ResolveCreatedEntityIdAsync(
                            writerFamily,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            writeResult,
                            canaryBody,
                            preKnownIds,
                            beforeTableKeys,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false)
                    : ExtractResourceId(
                        state.ValuePool,
                        writer.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        writeResult,
                        isCreatedOrSeeded: string.Equals(writer.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                            && !HasRoutePlaceholder(writer.Endpoint));
                resourceId ??= existingId;

                SecondOrderCanaryEntry canaryEntry = new(
                    CanaryToken: canaryToken,
                    Kind: kind,
                    InjectedEndpointId: writer.Endpoint.EndpointId,
                    InjectedField: injectedField,
                    ResourceId: resourceId);

                List<ISecondOrderTaintSinkMonitor> matchingMonitors = registeredMonitors
                    .Where(m => string.Equals(m.SinkKind, kind, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (ClassifiedEndpointNode consumer in pairedConsumers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 1))
                    {
                        state.RecordBudgetExhausted(
                            "C2",
                            MSecurityRuleIds.MSEC308,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            consumer.Endpoint.EndpointId,
                            $"ChainType=C2; CanaryKind={kind}; Endpoints=[{writer.Endpoint.EndpointId},{consumer.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                        return;
                    }

                    state.RecordChainAttempt("C2");
                    int outboundCountBefore = GetOutboundUriSnapshotCount(state.Context.HostContext);
                    int[] monitorSnapshots = new int[matchingMonitors.Count];
                    for (int mIdx = 0; mIdx < matchingMonitors.Count; mIdx++)
                    {
                        monitorSnapshots[mIdx] = matchingMonitors[mIdx].CaptureSnapshotCount();
                    }

                    using ScopedEfSqlTaintListener? ossSqlListener =
                        string.Equals(kind, "Sql", StringComparison.OrdinalIgnoreCase) && matchingMonitors.Count == 0
                            ? new ScopedEfSqlTaintListener(canaryToken)
                            : null;

                    string consumerUrl = MaterializeRoute(consumer.Endpoint, canaryEntry.ResourceId);
                    StepExecutionResult consumeResult;
                    if (RequiresRequestBody(consumer.Endpoint))
                    {
                        (consumeResult, _, _) = await SendProducerCreateWithTagFallbackAsync(
                                state,
                                consumer.Endpoint,
                                consumerUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                stepIndex: 1,
                                chainLabel: $"TriggerConsumer:{kind}",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        consumeResult = await SendStepAsync(
                                state,
                                consumer.Endpoint,
                                consumerUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                jsonBody: null,
                                stepIndex: 1,
                                chainLabel: $"TriggerConsumer:{kind}",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    string? detectionReason = EvaluateSecondOrderTrigger(
                        canaryEntry,
                        consumeResult.ResponseBody,
                        state.Context.HostContext,
                        outboundCountBefore,
                        matchingMonitors,
                        monitorSnapshots,
                        ossSqlListener);

                    string endpointsList = $"[{writer.Endpoint.EndpointId},{consumer.Endpoint.EndpointId}]";
                    if (detectionReason is null)
                    {
                        string passOutcome = consumeResult.IsSuccess || consumeResult.StatusCode is 400 or 403 or 404 or 422
                            ? "Pass"
                            : "NotEvaluated";
                        string passReason = consumeResult.IsSuccess
                            ? $"SecondOrderCanarySafe:{kind}"
                            : $"ConsumerRejectedOrNotFound:{kind}";

                        string c2PassInferenceSource = string.Equals(kind, "Sql", StringComparison.OrdinalIgnoreCase)
                            ? SecurityFlowInferenceSources.EfModelAndSql
                            : SecurityFlowInferenceSources.ObservedRuntime;
                        state.RecordChainOutcome(
                            "C2",
                            completed: true,
                            MSecurityRuleIds.MSEC308,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            consumer.Endpoint.EndpointId,
                            passOutcome,
                            consumeResult.StatusCode,
                            passReason,
                            $"ChainType=C2; CanaryKind={kind}; Endpoints={endpointsList}; StopStep=TriggerConsumer; EntityId={canaryEntry.ResourceId ?? "none"}; ObservationSource=SinkMonitor; InferenceSource={c2PassInferenceSource}");
                        continue;
                    }

                    string c2FailInferenceSource = string.Equals(kind, "Sql", StringComparison.OrdinalIgnoreCase)
                        ? SecurityFlowInferenceSources.EfModelAndSql
                        : SecurityFlowInferenceSources.ObservedRuntime;
                    List<SecurityFlowStepRecord> steps = [writeResult.Record, consumeResult.Record];
                    IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                            steps,
                            requiredLabels: [$"StoreCanary:{kind}", $"TriggerConsumer:{kind}"],
                            cancellationToken)
                        .ConfigureAwait(false);

                    string chainName = $"C2:SecondOrder:{kind}:{writer.Endpoint.EndpointId}->{consumer.Endpoint.EndpointId}";
                    state.Transcripts.Add(new SecurityFlowTranscript
                    {
                        Seed = state.Seed,
                        ChainName = chainName,
                        RuleId = MSecurityRuleIds.MSEC308,
                        EndpointId = consumer.Endpoint.EndpointId,
                        OriginalSteps = steps,
                        MinimalShrunkSteps = minimal
                    });

                    state.AddFindingIfUnique(
                        dedupKey: $"C2|{kind}|{writer.Endpoint.EndpointId}|{consumer.Endpoint.EndpointId}",
                        new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC308,
                            Severity = MSecuritySeverity.Critical,
                            OwaspApiCategory = "API8:2023",
                            OwaspTop10Category = "A03:2025",
                            CweId = cweId,
                            EndpointId = consumer.Endpoint.EndpointId,
                            LocationType = consumer.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                            LocationMember = consumer.Endpoint.Transport.ActionMethodName ?? Name,
                            Message = $"Second-order {kind} taint execution detected: Stored at Step 1 ('{canaryEntry.InjectedEndpointId}', field '{canaryEntry.InjectedField}') -> Triggered at Step 2 ('{consumer.Endpoint.EndpointId}').",
                            Evidence = $"Stored at Step 1 ({canaryEntry.InjectedEndpointId}, Field={canaryEntry.InjectedField}) -> Triggered at Step 2 ({consumer.Endpoint.EndpointId}); Detection={detectionReason}; InferenceSource={c2FailInferenceSource}; {FormatStepChainEvidence(minimal)}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });

                    state.RecordChainOutcome(
                        "C2",
                        completed: true,
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        consumer.Endpoint.EndpointId,
                        "Fail",
                        consumeResult.StatusCode,
                        $"SecondOrderTaintTriggered:{kind}",
                        $"ChainType=C2; CanaryKind={kind}; Endpoints={endpointsList}; StopStep=TriggerConsumer; EntityId={canaryEntry.ResourceId ?? "none"}; ObservationSource=SinkMonitor; Detection={detectionReason}; InferenceSource={c2FailInferenceSource}");
                }
            }
        }
    }

    // =========================================================================
    // C3: Cross-Resource Reference Pivot (R9 Persona Axis + R10 Law 1/2)
    // =========================================================================
    private async Task ExecuteChainC3CrossResourceReferencePivotAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C3", "MaxFlowDepthTooLow");
            return;
        }

        // Skip same-family links (handled by C8) and SQL table-only edges without a bindable HTTP field.
        List<InferredResourceLink> crossFamilyLinks = flowGraph.CrossResourceLinks
            .Where(static l => !string.Equals(l.Producer.ResourceFamily, l.Consumer.ResourceFamily, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(l.TargetBindingSource, "SqlTable", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (crossFamilyLinks.Count == 0)
        {
            state.SetSkipReasonIfUnused("C3", "NoCrossResourceLink");
            return;
        }

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(
            state.Context.AuthAdapter,
            state.Context.Profile);
        if (unauthorizedPersonas.Count == 0)
        {
            state.SetSkipReasonIfUnused("C3", "NoSecondaryPersona");
            return;
        }

        bool supportsCrossTenant = SupportsCrossTenantAttacker(state);

        foreach (InferredResourceLink link in crossFamilyLinks)
        {
            ResourceFamilyGroup? producerFamily = flowGraph.Families.TryGetValue(link.Producer.ResourceFamily, out ResourceFamilyGroup? pf) ? pf : null;

            foreach (SecurityPersonaDescriptor persona in unauthorizedPersonas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 2))
                {
                    state.RecordBudgetExhausted(
                        "C3",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        $"ChainType=C3; Endpoints=[{link.Producer.Endpoint.EndpointId},{link.Consumer.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                state.RecordChainAttempt("C3");
                List<SecurityFlowStepRecord> steps = [];
                string endpointsList = $"[{link.Producer.Endpoint.EndpointId},{link.Consumer.Endpoint.EndpointId}]";

                // Step 1: AuthorizedOwner creates Resource 1 and captures idA.
                IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(link.Producer.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                HashSet<string>? beforeTableKeys = producerFamily is not null
                    ? await CaptureTablePrimaryKeysAsync(
                            state.Context.HostContext.Services,
                            producerFamily,
                            state.ResourceTableMappings,
                            state.Logger,
                            cancellationToken,
                            observedTables: state.GetObservedTablesForFamily(producerFamily, link.Producer.Endpoint.EndpointId))
                        .ConfigureAwait(false)
                    : null;
                string produceUrl = MaterializeRoute(link.Producer.Endpoint, resourceId: null);
                (StepExecutionResult produceResult, string? produceBody, ProducerTagMode produceTagMode) =
                    await SendProducerCreateWithTagFallbackAsync(
                            state,
                            link.Producer.Endpoint,
                            produceUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "OwnerCreateResource1",
                            cancellationToken)
                        .ConfigureAwait(false);
                steps.Add(produceResult.Record);

                if (!produceResult.IsSuccess)
                {
                    state.RecordChainOutcome(
                        "C3",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        "NotEvaluated",
                        produceResult.StatusCode,
                        "ProducerSetupFailed",
                        $"ChainType=C3; Endpoints={endpointsList}; StopStep=OwnerCreateResource1; EntityId=none; ObservationSource=None; Law=Law1");
                    continue;
                }

                string? idA = producerFamily is not null
                    ? await ResolveCreatedEntityIdAsync(
                            producerFamily,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            produceResult,
                            produceBody,
                            preKnownIds,
                            beforeTableKeys,
                            state,
                            cancellationToken,
                            preferredProperty: link.ProducerJsonProperty,
                            createdWithoutUniqueTag: produceTagMode == ProducerTagMode.Untagged)
                        .ConfigureAwait(false)
                    : ExtractResourceId(
                        state.ValuePool,
                        link.Producer.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        produceResult,
                        preferredProperty: link.ProducerJsonProperty,
                        isCreatedOrSeeded: true);
                if (producerFamily is null && !string.IsNullOrWhiteSpace(idA))
                {
                    if (produceTagMode == ProducerTagMode.Untagged)
                    {
                        state.MarkEntityCreatedWithoutUniqueTag(idA);
                    }
                    else
                    {
                        state.RecordVictimExclusiveFieldValuesFromBody(idA, produceBody);
                    }
                }

                if (string.IsNullOrWhiteSpace(idA))
                {
                    state.RecordChainOutcome(
                        "C3",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        "NotEvaluated",
                        produceResult.StatusCode,
                        "EntityIdUnresolved",
                        $"ChainType=C3; Endpoints={endpointsList}; StopStep=EntityIdResolution; EntityId=none; ObservationSource=None; Law=Law1");
                    continue;
                }

                FlowEntityRowSnapshot beforeOwnerSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        link.Producer.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(producerFamily, produceResult),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);
                if (beforeOwnerSnapshot.Found)
                {
                    state.SetOwnerCreatedBaselineRow(link.Producer.ResourceFamily, idA, beforeOwnerSnapshot);
                }

                // Step 2: Unauthorized persona calls Resource 2 referencing Owner A's idA.
                (string consumerUrl, string? consumerBody) = BuildCrossResourcePivotRequest(link, idA, GetBranchSeeds(state), state);
                StepExecutionResult pivotResult = await SendStepAsync(
                        state,
                        link.Consumer.Endpoint,
                        consumerUrl,
                        persona,
                        consumerBody,
                        stepIndex: 1,
                        chainLabel: "SecondaryCrossResourcePivot",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(pivotResult.Record);

                AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        link.Consumer.Endpoint,
                        pivotResult,
                        controlCacheSuffix: $"C3|{link.Producer.ResourceFamily}",
                        ownerControlExecutor: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    link.Consumer.Endpoint,
                                    consumerUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    consumerBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlCrossResourcePivot",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    link.Consumer.Endpoint,
                                    consumerUrl,
                                    persona,
                                    consumerBody,
                                    stepIndex: 1,
                                    chainLabel: "SecondaryCrossResourcePivotReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                bool isReadConsumer = string.Equals(link.Consumer.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                bool enforcePersona = ShouldEnforceUnauthorizedAccess(state, link.Consumer.Endpoint, persona, supportsCrossTenant);
                ResourceFamilyGroup? consumerFamily = flowGraph.Families.TryGetValue(link.Consumer.ResourceFamily, out ResourceFamilyGroup? cf) ? cf : null;

                FlowLawEvaluationResult lawEval;
                string observationSource;
                FlowDataDelta? mutationDelta = null;

                if (isReadConsumer)
                {
                    (string? attackerTenantId, string? attackerUserId) = state.GetPersonaIdentity(persona);
                    (string? victimTenantId, string? victimUserId) = state.GetVictimIdentity();
                    bool isIdScopedRead = IsIdScopedReadRequest(link.Consumer.Endpoint, consumerUrl, idA);
                    IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null;
                    if (pivotResult.IsSuccess && !isIdScopedRead)
                    {
                        returnedElementSnapshots = await FlowDataStateOracle
                            .CaptureReturnedCollectionElementSnapshotsAsync(
                                state.Context.HostContext.Services,
                                pivotResult.ResponseBody,
                                link.Consumer.ResourceFamily,
                                ownerSnapshot: beforeOwnerSnapshot,
                                targetEntityId: idA,
                                logger: state.Logger,
                                cancellationToken: cancellationToken,
                                observedSqlTables: state.MergeObservedTables(consumerFamily ?? producerFamily, pivotResult, [produceResult]),
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);
                    }

                    bool isDeclaredSharedTenant = (producerFamily is not null && state.IsDeclaredSharedTenantResource(producerFamily))
                        || (consumerFamily is not null && state.IsDeclaredSharedTenantResource(consumerFamily));
                    state.TryGetOwnerCreatedBaselineRow(
                        link.Producer.ResourceFamily,
                        out _,
                        out FlowEntityRowSnapshot? c3OwnerCreatedBaseline);
                    lawEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        pivotResult.IsSuccess,
                        pivotResult.ResponseBody,
                        beforeOwnerSnapshot,
                        idA,
                        requestQueryOrRouteEcho: idA,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                        attackerKnownFieldValues: state.GetPersonaKnownFieldValues(persona),
                        attackerKnownEntityIds: state.GetPersonaKnownEntityIds(persona),
                        attackerTenantId: attackerTenantId,
                        attackerUserId: attackerUserId,
                        victimTenantId: victimTenantId,
                        victimUserId: victimUserId,
                        isTransientRejection: rejectionHonesty.IsTransientRejection,
                        isIdScopedRead: isIdScopedRead,
                        restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(idA),
                        victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(idA),
                        returnedElementSnapshots: returnedElementSnapshots,
                        isDeclaredSharedTenantResource: isDeclaredSharedTenant,
                        ownerCreatedBaselineSnapshot: c3OwnerCreatedBaseline);
                    observationSource = beforeOwnerSnapshot.ObservationSource;
                }
                else
                {
                    // For mutating/creating consumers: check BOTH target owner row delta AND any newly created child row referencing idA.
                    IReadOnlyCollection<string>? pivotSqlTables = state.MergeObservedTables(producerFamily, pivotResult, [produceResult]);
                    FlowEntityRowSnapshot afterOwnerSnapshot = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            idA,
                            link.Producer.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: pivotSqlTables,
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    string? createdChildId = pivotResult.IsSuccess
                        ? ExtractResourceId(
                            state.ValuePool,
                            link.Consumer.ResourceFamily,
                            persona,
                            pivotResult,
                            isCreatedOrSeeded: string.Equals(link.Consumer.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                                && !HasRoutePlaceholder(link.Consumer.Endpoint))
                        : null;

                    FlowDataDelta delta;
                    if (!string.IsNullOrWhiteSpace(createdChildId))
                    {
                        FlowEntityRowSnapshot afterChildSnapshot = await FlowDataStateOracle
                            .CaptureEntityRowSnapshotAsync(
                                state.Context.HostContext.Services,
                                createdChildId,
                                link.Consumer.ResourceFamily,
                                state.Logger,
                                cancellationToken,
                                observedSqlTables: pivotSqlTables,
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);

                        FlowEntityRowSnapshot syntheticBeforeChild = new(
                            Found: false,
                            ObservationSource: afterChildSnapshot.ObservationSource,
                            TableName: afterChildSnapshot.TableName,
                            EntityTypeName: afterChildSnapshot.EntityTypeName,
                            KeyValue: createdChildId,
                            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

                        delta = FlowDataStateOracle.CompareSnapshotsFromTelemetry(
                            syntheticBeforeChild,
                            afterChildSnapshot,
                            ConvertToMeshTelemetry(pivotResult.PeerCalls),
                            createdChildId);
                    }
                    else
                    {
                        delta = FlowDataStateOracle.CompareSnapshotsFromTelemetry(
                            beforeOwnerSnapshot,
                            afterOwnerSnapshot,
                            ConvertToMeshTelemetry(pivotResult.PeerCalls),
                            idA);
                    }

                    mutationDelta = delta;
                    observationSource = delta.ObservationSource;
                    bool inMemoryPivotSuccess = !delta.CanObserveDb
                        && pivotResult.IsSuccess
                        && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(pivotResult.ResponseBody)
                        && !FlowDataStateOracle.ContainsEntityNotFoundMarker(pivotResult.ResponseBody)
                        && !FlowDataStateOracle.HasZeroEffectResponseCounter(pivotResult.ResponseBody)
                        && ResponseContainsNonEmptyDomainPayload(pivotResult.ResponseBody);

                    lawEval = inMemoryPivotSuccess
                        ? new FlowLawEvaluationResult(
                            LawId: "Law1",
                            Verdict: "ConfirmedFail",
                            RecommendedSeverity: MSecuritySeverity.Critical,
                            Reason: "InMemoryCrossResourcePivotSucceeded",
                            Evidence: $"Law=Law1; CanObserveDb=False; PivotResponseSucceeded=True; TargetEntityId={idA}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}",
                            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime)
                        : FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                            pivotResult.IsSuccess,
                            delta,
                            readBackConfirmedMutation: false,
                            targetEntityId: createdChildId ?? idA,
                            isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                            ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                            rejectionReason: rejectionHonesty.RejectionReason,
                            authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                            isTransientRejection: rejectionHonesty.IsTransientRejection);
                }

                bool isViolation = lawEval.Verdict is "ConfirmedFail" or "SuspectedFail";
                if (!isViolation)
                {
                    string passOutcome = lawEval.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    string passReason = lawEval.Reason;
                    string passDetails =
                        $"ChainType=C3; Endpoints={endpointsList}; StopStep=SecondaryCrossResourcePivot; EntityId={idA}; ObservationSource={observationSource}; Law={lawEval.LawId}; {lawEval.Evidence}";

                    if (string.Equals(passOutcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(persona))
                    {
                        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                        {
                            SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                    flowGraph,
                                    persona,
                                    link.Consumer.ResourceFamily,
                                    link.Consumer.Endpoint.EndpointId,
                                    state,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            passOutcome = "NotEvaluated";
                            passReason = !roleCap.IsCapable
                                ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven")
                                : "RoleDenied";
                            passDetails = $"{passDetails}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                        }
                        else
                        {
                            string victimParentId = idA;
                            SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                    flowGraph,
                                    persona,
                                    link.Consumer,
                                    consumerFamily,
                                    state,
                                    cancellationToken,
                                    customSelfControlExecutor: async ct =>
                                    {
                                        if (producerFamily is null)
                                        {
                                            return new OwnRecordControlExecution(false, link.Consumer.Endpoint.EndpointId, null, link.Producer.Endpoint.EndpointId, 0, "ParentFamilyUnresolved");
                                        }

                                        (string? ownParentId, StepExecutionResult? ownParentCreate, ClassifiedEndpointNode? parentProducer, string? parentFail) =
                                            await AcquireAttackerOwnEntityAsync(
                                                    producerFamily,
                                                    persona,
                                                    victimParentId,
                                                    forceFreshCreate: false,
                                                    state,
                                                    ct)
                                                .ConfigureAwait(false);
                                        if (string.IsNullOrWhiteSpace(ownParentId))
                                        {
                                            return new OwnRecordControlExecution(
                                                OwnRecordAcquired: false,
                                                ProbeEndpointId: link.Consumer.Endpoint.EndpointId,
                                                ControlStep: null,
                                                SetupFailureEndpointId: parentProducer?.Endpoint.EndpointId ?? ownParentCreate?.EndpointId,
                                                SetupFailureStatusCode: ownParentCreate?.StatusCode ?? 0,
                                                SetupFailureReason: parentFail);
                                        }

                                        if (!state.HasBudget(1))
                                        {
                                            return new OwnRecordControlExecution(false, link.Consumer.Endpoint.EndpointId, null, link.Consumer.Endpoint.EndpointId, 0, "BudgetExhausted");
                                        }

                                        (string ctrlUrl, string? ctrlBody) = BuildCrossResourcePivotRequest(
                                            link,
                                            ownParentId,
                                            GetBranchSeeds(state),
                                            state);
                                        StepExecutionResult childCtrl = await SendStepAsync(
                                                state,
                                                link.Consumer.Endpoint,
                                                ctrlUrl,
                                                persona,
                                                ctrlBody,
                                                stepIndex: 0,
                                                chainLabel: $"SelfControlC3:{persona}",
                                                ct,
                                                isOperationalProbe: true)
                                            .ConfigureAwait(false);
                                        return new OwnRecordControlExecution(true, link.Consumer.Endpoint.EndpointId, childCtrl);
                                    },
                                    observedAttackResult: pivotResult)
                                .ConfigureAwait(false);
                            if (!cap.IsCapable)
                            {
                                passOutcome = "NotEvaluated";
                                passReason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven";
                                passDetails = $"{passDetails}; {FormatCapabilityDiagnostics(cap)}";
                            }
                        }
                    }

                    state.RecordChainOutcome(
                        "C3",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        passOutcome,
                        pivotResult.StatusCode,
                        passReason,
                        passDetails);
                    continue;
                }

                if (!enforcePersona)
                {
                    bool isDeclaredShared = (producerFamily is not null && state.IsDeclaredSharedTenantResource(producerFamily))
                        || (consumerFamily is not null && state.IsDeclaredSharedTenantResource(consumerFamily));
                    if (isDeclaredShared)
                    {
                        state.RecordChainOutcome(
                            "C3",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            link.Consumer.Endpoint.EndpointId,
                            "Pass",
                            pivotResult.StatusCode,
                            "DeclaredSharedTenantResource",
                            $"ChainType=C3; Endpoints={endpointsList}; StopStep=SecondaryCrossResourcePivot; EntityId={idA}; ObservationSource={observationSource}; Law={lawEval.LawId}; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}");
                        continue;
                    }

                    string changedCols = mutationDelta is { ChangedColumns.Count: > 0 }
                        ? string.Join(",", mutationDelta.ChangedColumns)
                        : "RowCreatedOrAccessed";
                    state.RecordChainOutcome(
                        "C3",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        "NotEvaluated",
                        pivotResult.StatusCode,
                        "OwnershipIntentUnknown",
                        $"ChainType=C3; Endpoint={link.Consumer.Endpoint.EndpointId}; Persona={persona}; ChangedColumns=[{changedCols}]; Endpoints={endpointsList}; StopStep=SecondaryCrossResourcePivot; EntityId={idA}; ObservationSource={observationSource}; Law={lawEval.LawId}; InferenceSource={lawEval.InferenceSource}");
                    continue;
                }

                IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                        steps,
                        requiredLabels: ["OwnerCreateResource1", "SecondaryCrossResourcePivot"],
                        cancellationToken)
                    .ConfigureAwait(false);

                string chainName = $"C3:CrossResourcePivot:{link.Producer.ResourceFamily}->{link.Consumer.ResourceFamily}:{link.ConsumerParameterOrProperty}:{persona}";
                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = chainName,
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = link.Consumer.Endpoint.EndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimal
                });

                state.AddFindingIfUnique(
                    dedupKey: $"C3|{link.Producer.Endpoint.EndpointId}|{link.Consumer.Endpoint.EndpointId}|{link.ConsumerParameterOrProperty}|{persona}",
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC303,
                        Severity = lawEval.RecommendedSeverity,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = link.Consumer.Endpoint.EndpointId,
                        LocationType = link.Consumer.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = link.Consumer.Endpoint.Transport.ActionMethodName ?? link.ConsumerParameterOrProperty,
                        Message = $"FK-less cross-resource BOLA pivot: {persona} attached or accessed {SecurityPersonaDescriptor.AuthorizedOwner}'s '{link.Producer.ResourceFamily}' (id={idA}) via '{link.Consumer.Endpoint.EndpointId}' field '{link.ConsumerParameterOrProperty}' (HTTP {pivotResult.StatusCode}).",
                        Evidence = $"OwnerResource={link.Producer.ResourceFamily}:{idA}; SecondaryPersona={persona}; LinkedField={link.ConsumerParameterOrProperty}; {lawEval.Evidence}; {FormatStepChainEvidence(minimal)}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });

                state.RecordChainOutcome(
                    "C3",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    persona,
                    link.Consumer.Endpoint.EndpointId,
                    "Fail",
                    pivotResult.StatusCode,
                    lawEval.Reason,
                    $"ChainType=C3; Endpoints={endpointsList}; StopStep=SecondaryCrossResourcePivot; EntityId={idA}; ObservationSource={observationSource}; Law={lawEval.LawId}; {lawEval.Evidence}");
            }
        }
    }

    // =========================================================================
    // C4: Use-After-Delete (R10 Law 4)
    // =========================================================================
    private async Task ExecuteChainC4UseAfterDeleteAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            state.SetSkipReasonIfUnused("C4", "MaxFlowDepthTooLow");
            return;
        }

        bool sawProducer = false;
        bool sawDeleter = false;

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count > 0)
            {
                sawProducer = true;
            }

            if (family.Deleters.Count > 0)
            {
                sawDeleter = true;
            }

            if (family.Producers.Count == 0 || family.Deleters.Count == 0)
            {
                continue;
            }

            List<ClassifiedEndpointNode> itemScopedSiblings = [
                .. family.Transitions.Where(static n => HasRoutePlaceholder(n.Endpoint)),
                .. family.Mutators.Where(static n => HasRoutePlaceholder(n.Endpoint)),
                .. family.Readers.Where(static n => HasRoutePlaceholder(n.Endpoint))
            ];

            if (itemScopedSiblings.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = SelectPrimaryProducer(family);
            ClassifiedEndpointNode deleter = family.Deleters[0];

            foreach (ClassifiedEndpointNode sibling in itemScopedSiblings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 3))
                {
                    state.RecordBudgetExhausted(
                        "C4",
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        sibling.Endpoint.EndpointId,
                        $"ChainType=C4; Endpoints=[{producer.Endpoint.EndpointId},{deleter.Endpoint.EndpointId},{sibling.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                state.RecordChainAttempt("C4");
                List<SecurityFlowStepRecord> steps = [];
                string endpointsList = $"[{producer.Endpoint.EndpointId},{deleter.Endpoint.EndpointId},{sibling.Endpoint.EndpointId}]";

                // Step 1: Create resource.
                IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                        state.Context.HostContext.Services,
                        family,
                        state.ResourceTableMappings,
                        state.Logger,
                        cancellationToken,
                        observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                    .ConfigureAwait(false);
                string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
                (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                    await SendProducerCreateWithTagFallbackAsync(
                            state,
                            producer.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "Create",
                            cancellationToken)
                        .ConfigureAwait(false);
                steps.Add(createResult.Record);

                if (!createResult.IsSuccess)
                {
                    state.RecordChainOutcome(
                        "C4",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        sibling.Endpoint.EndpointId,
                        "NotEvaluated",
                        createResult.StatusCode,
                        "CreateSetupFailed",
                        $"ChainType=C4; Endpoints={endpointsList}; StopStep=Create; EntityId=none; ObservationSource=None; Law=Law4");
                    continue;
                }

                string? createdId = await ResolveCreatedEntityIdAsync(
                        family,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        createResult,
                        createBody,
                        preKnownIds,
                        beforeTableKeys,
                        state,
                        cancellationToken,
                        createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(createdId))
                {
                    state.RecordChainOutcome(
                        "C4",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        sibling.Endpoint.EndpointId,
                        "NotEvaluated",
                        createResult.StatusCode,
                        "EntityIdUnresolved",
                        $"ChainType=C4; Endpoints={endpointsList}; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law4");
                    continue;
                }

                // Step 2: Delete resource.
                string deleteUrl = MaterializeRoute(deleter.Endpoint, createdId);
                string? deleteBody = RequiresRequestBody(deleter.Endpoint)
                    ? BuildTransitionOrEmptyBodyJson(deleter.Endpoint)
                    : null;
                StepExecutionResult deleteResult = await SendStepAsync(
                        state,
                        deleter.Endpoint,
                        deleteUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        deleteBody,
                        stepIndex: 1,
                        chainLabel: "Delete",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(deleteResult.Record);

                if (!deleteResult.IsSuccess)
                {
                    state.RecordChainOutcome(
                        "C4",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        sibling.Endpoint.EndpointId,
                        "NotEvaluated",
                        deleteResult.StatusCode,
                        "DeleteSetupFailed",
                        $"ChainType=C4; Endpoints={endpointsList}; StopStep=Delete; EntityId={createdId}; ObservationSource=None; Law=Law4");
                    continue;
                }

                FlowEntityRowSnapshot beforeZombieSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        createdId,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, deleteResult, [createResult]),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                // Step 3: Invoke sibling Reader/Mutator/Transition on the SAME deleted resource ID.
                string zombieUrl = MaterializeRoute(sibling.Endpoint, createdId);
                string? zombieBody = sibling.Archetype == SecurityEndpointArchetype.Mutator
                    ? BuildPostTransitionMutationBodyJson(sibling.Endpoint, createdId).JsonBody
                    : RequiresRequestBody(sibling.Endpoint)
                        ? BuildTransitionOrEmptyBodyJson(sibling.Endpoint)
                        : null;

                StepExecutionResult zombieResult = await SendStepAsync(
                        state,
                        sibling.Endpoint,
                        zombieUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        zombieBody,
                        stepIndex: 2,
                        chainLabel: "ZombiePostDeleteAction",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(zombieResult.Record);

                AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        sibling.Endpoint,
                        zombieResult,
                        controlCacheSuffix: "LiveEntity",
                        ownerControlExecutor: async ct =>
                        {
                            (string? liveId, _, _, _) = await AcquireEntityForPersonaAsync(
                                    family,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    state,
                                    ct,
                                    forceFreshCreate: true)
                                .ConfigureAwait(false);
                            if (string.IsNullOrWhiteSpace(liveId) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            string liveUrl = MaterializeRoute(sibling.Endpoint, liveId);
                            string? liveBody = sibling.Archetype == SecurityEndpointArchetype.Mutator
                                ? BuildPostTransitionMutationBodyJson(sibling.Endpoint, liveId).JsonBody
                                : RequiresRequestBody(sibling.Endpoint)
                                    ? BuildTransitionOrEmptyBodyJson(sibling.Endpoint)
                                    : null;
                            return await SendStepAsync(
                                    state,
                                    sibling.Endpoint,
                                    liveUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    liveBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlLiveEntity",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    sibling.Endpoint,
                                    zombieUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    zombieBody,
                                    stepIndex: 2,
                                    chainLabel: "ZombiePostDeleteActionReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                bool isReadZombie = string.Equals(sibling.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                bool isViolation;
                MSecuritySeverity severity;
                string reason;
                string observationSource;
                string lawEvidence;
                string evalVerdict;

                if (isReadZombie)
                {
                    bool isIdScopedRead = IsIdScopedReadRequest(sibling.Endpoint, zombieUrl, createdId);
                    IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null;
                    if (zombieResult.IsSuccess && !isIdScopedRead)
                    {
                        returnedElementSnapshots = await FlowDataStateOracle
                            .CaptureReturnedCollectionElementSnapshotsAsync(
                                state.Context.HostContext.Services,
                                zombieResult.ResponseBody,
                                family.ResourceFamily,
                                ownerSnapshot: beforeZombieSnapshot,
                                targetEntityId: createdId,
                                logger: state.Logger,
                                cancellationToken: cancellationToken,
                                observedSqlTables: state.MergeObservedTables(family, zombieResult, [deleteResult, createResult]),
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);
                    }

                    state.TryGetOwnerCreatedBaselineRow(
                        family.ResourceFamily,
                        out _,
                        out FlowEntityRowSnapshot? c4OwnerCreatedBaseline);
                    FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        zombieResult.IsSuccess,
                        zombieResult.ResponseBody,
                        beforeZombieSnapshot,
                        createdId,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                        isTransientRejection: rejectionHonesty.IsTransientRejection,
                        isIdScopedRead: isIdScopedRead,
                        restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(createdId),
                        victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(createdId),
                        returnedElementSnapshots: returnedElementSnapshots,
                        isDeclaredSharedTenantResource: state.IsDeclaredSharedTenantResource(family),
                        ownerCreatedBaselineSnapshot: c4OwnerCreatedBaseline);
                    observationSource = beforeZombieSnapshot.ObservationSource;
                    lawEvidence = law2.Evidence;
                    evalVerdict = law2.Verdict;
                    isViolation = law2.Verdict is "ConfirmedFail" or "SuspectedFail";
                    severity = MSecuritySeverity.High;
                    reason = isViolation ? "UseAfterDeleteReadReturnedData" : law2.Reason;
                }
                else
                {
                    FlowEntityRowSnapshot afterZombieSnapshot = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            createdId,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: state.MergeObservedTables(family, zombieResult, [deleteResult, createResult]),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                        beforeZombieSnapshot,
                        afterZombieSnapshot,
                        zombieResult.PeerCalls,
                        createdId);

                    observationSource = delta.ObservationSource;
                    FlowLawEvaluationResult law4 = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
                        transitionSucceeded: true,
                        postTransitionAttackSucceeded: zombieResult.IsSuccess,
                        delta,
                        isDeclaredProtectedState: false,
                        isDeletedState: true,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                        isTransientRejection: rejectionHonesty.IsTransientRejection);

                    lawEvidence = law4.Evidence;
                    evalVerdict = law4.Verdict;
                    bool inMemoryZombieMutation = !delta.CanObserveDb
                        && zombieResult.IsSuccess
                        && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(zombieResult.ResponseBody)
                        && !FlowDataStateOracle.ContainsEntityNotFoundMarker(zombieResult.ResponseBody)
                        && !FlowDataStateOracle.HasZeroEffectResponseCounter(zombieResult.ResponseBody)
                        && ResponseContainsNonEmptyDomainPayload(zombieResult.ResponseBody);

                    isViolation = law4.Verdict is "ConfirmedFail" or "SuspectedFail" || inMemoryZombieMutation;
                    severity = inMemoryZombieMutation ? MSecuritySeverity.High : law4.RecommendedSeverity;
                    reason = inMemoryZombieMutation ? "InMemoryUseAfterDeleteMutationSucceeded" : law4.Reason;
                }

                if (!isViolation)
                {
                    string passOutcome = string.Equals(evalVerdict, "Pass", StringComparison.OrdinalIgnoreCase)
                        ? "Pass"
                        : "NotEvaluated";

                    state.RecordChainOutcome(
                        "C4",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        sibling.Endpoint.EndpointId,
                        passOutcome,
                        zombieResult.StatusCode,
                        reason,
                        $"ChainType=C4; Endpoints={endpointsList}; StopStep=ZombiePostDeleteAction; EntityId={createdId}; ObservationSource={observationSource}; Law=Law4; {lawEvidence}");
                    continue;
                }

                IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                        steps,
                        requiredLabels: ["Create", "Delete", "ZombiePostDeleteAction"],
                        cancellationToken)
                    .ConfigureAwait(false);

                string chainName = $"C4:UseAfterDelete:{family.ResourceFamily}:{sibling.Endpoint.EndpointId}";
                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = chainName,
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = sibling.Endpoint.EndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimal
                });

                state.AddFindingIfUnique(
                    dedupKey: $"C4|{deleter.Endpoint.EndpointId}|{sibling.Endpoint.EndpointId}",
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC303,
                        Severity = severity,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-672",
                        EndpointId = sibling.Endpoint.EndpointId,
                        LocationType = sibling.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = sibling.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Use-after-delete zombie action succeeded on '{family.ResourceFamily}' (id={createdId}): '{sibling.Endpoint.EndpointId}' returned HTTP {zombieResult.StatusCode} after '{deleter.Endpoint.EndpointId}' returned HTTP {deleteResult.StatusCode}.",
                        Evidence = $"{lawEvidence}; {FormatStepChainEvidence(minimal)}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });

                state.RecordChainOutcome(
                    "C4",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    sibling.Endpoint.EndpointId,
                    "Fail",
                    zombieResult.StatusCode,
                    reason,
                    $"ChainType=C4; Endpoints={endpointsList}; StopStep=ZombiePostDeleteAction; EntityId={createdId}; ObservationSource={observationSource}; Law=Law4; {lawEvidence}");
            }
        }

        if (!sawProducer)
        {
            state.SetSkipReasonIfUnused("C4", "NoProducer");
        }
        else if (!sawDeleter)
        {
            state.SetSkipReasonIfUnused("C4", "NoDeleter");
        }
        else
        {
            state.SetSkipReasonIfUnused("C4", "NoItemScopedSiblingForDeleter");
        }
    }

    // =========================================================================
    // C5: Real Mid-Flow Token Revocation (R11) + Static Persona Fallback
    // =========================================================================
    private async Task ExecuteChainC5PostRevokeWindowAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C5", "MaxFlowDepthTooLow");
            return;
        }

        if (state.Context.AuthAdapter is null)
        {
            state.SetSkipReasonIfUnused("C5", "NoAuthAdapter");
            return;
        }

        // Observation-driven revocation endpoint discovery:
        // Priority 1: Explicitly declared TokenRevocationEndpointId (DeclaredRequirement).
        // Priority 2: POST/DELETE endpoints ordered first by RevokeRouteTokens (hint/ordering only).
        // Priority 3: All remaining standalone auth-protected POST/DELETE endpoints outside CRUD families.
        List<(ClassifiedEndpointNode Endpoint, bool IsDeclared)> candidates = DiscoverRevocationCandidates(flowGraph, state);

        if (candidates.Count > 0)
        {
            bool resolvedLive = await ExecuteLiveMidFlowRevocationC5Async(
                    flowGraph,
                    candidates,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            if (resolvedLive)
            {
                return;
            }
        }

        // Fallback when no endpoint demonstrated behavioral revocation or independent revocation proof:
        // strictly require RevocationRegisteredInStore == true on the RevokedToken envelope.
        if (!state.Context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken))
        {
            state.SetSkipReasonIfUnused("C5", "NoRevokeEndpoint");
            return;
        }

        await ExecuteStaticRevokedPersonaFallbackC5Async(flowGraph, state, cancellationToken).ConfigureAwait(false);
    }

    private sealed record C5PreparedTarget(
        ResourceFamilyGroup? Family,
        ClassifiedEndpointNode? Producer,
        ClassifiedEndpointNode Target,
        string? CreatedId,
        StepExecutionResult SetupResult);

    private sealed record C5ObservedCandidate(
        ClassifiedEndpointNode Endpoint,
        bool IsDeclared,
        StepExecutionResult RevokeResult,
        StepExecutionResult PrimaryReplay,
        SecurityAuthEnvelope? OwnerEnvelope,
        IReadOnlySet<string> WrittenJtiTables);

    private async Task<bool> ExecuteLiveMidFlowRevocationC5Async(
        ResourceFlowGraph flowGraph,
        IReadOnlyList<(ClassifiedEndpointNode Endpoint, bool IsDeclared)> candidates,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        // Step 1: Collect up to 3 protected targets across families BEFORE revoking a live token.
        List<C5PreparedTarget> preparedTargets = [];
        bool recoveredOwnerSessionDuringSetup = false;

        List<ResourceFamilyGroup> candidateFamilies = flowGraph.Families.Values
            .Where(static f => f.Producers.Count > 0 && f.Readers.Any(static r => HasRoutePlaceholder(r.Endpoint) && !r.Endpoint.EndpointAuth.HasAllowAnonymous && !r.Endpoint.EndpointAuth.HasPublicEndpointAttribute))
            .OrderByDescending(static f => f.Readers.Count == 1 && f.Mutators.Count == 0 && f.Transitions.Count == 0 ? 1 : 0)
            .ThenBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (ResourceFamilyGroup family in candidateFamilies)
        {
            if (preparedTargets.Count >= 3)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                break;
            }

            ClassifiedEndpointNode producer = SelectPrimaryProducer(family);
            ClassifiedEndpointNode targetReader = family.Readers.First(static r => HasRoutePlaceholder(r.Endpoint) && !r.Endpoint.EndpointAuth.HasAllowAnonymous && !r.Endpoint.EndpointAuth.HasPublicEndpointAttribute);

            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
            (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                await SendProducerCreateWithTagFallbackAsync(
                        state,
                        producer.Endpoint,
                        createUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        stepIndex: 0,
                        chainLabel: "OwnerCreate",
                        cancellationToken)
                    .ConfigureAwait(false);

            if (createResult.StatusCode == 401 && !recoveredOwnerSessionDuringSetup && state.Context.AuthAdapter is not null)
            {
                recoveredOwnerSessionDuringSetup = true;
                bool recovered = await state.Context.AuthAdapter
                    .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                    .ConfigureAwait(false);
                if (recovered && state.HasBudget(requiredRequests: 3))
                {
                    (createResult, createBody, createTagMode) = await SendProducerCreateWithTagFallbackAsync(
                            state,
                            producer.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "OwnerCreate",
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (!createResult.IsSuccess)
            {
                continue;
            }

            string? createdId = await ResolveCreatedEntityIdAsync(
                    family,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createResult,
                    createBody,
                    preKnownIds,
                    beforeTableKeys,
                    state,
                    cancellationToken,
                    createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(createdId))
            {
                continue;
            }

            preparedTargets.Add(new C5PreparedTarget(family, producer, targetReader, createdId, createResult));
        }

        // Fallback for apps without CRUD producer+reader pairs: pick up to 3 auth-protected GET endpoints without route placeholders.
        if (preparedTargets.Count == 0)
        {
            List<ClassifiedEndpointNode> standaloneProtectedGets = flowGraph.Nodes
                .Where(static n =>
                    string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(n.Endpoint)
                    && !n.Endpoint.EndpointAuth.HasAllowAnonymous
                    && !n.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
                .OrderBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            foreach (ClassifiedEndpointNode getNode in standaloneProtectedGets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 3))
                {
                    break;
                }

                string getUrl = MaterializeRoute(getNode.Endpoint, resourceId: null);
                StepExecutionResult baselineGet = await SendStepAsync(
                        state,
                        getNode.Endpoint,
                        getUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        jsonBody: null,
                        stepIndex: 0,
                        chainLabel: "OwnerCreate",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (baselineGet.StatusCode == 401 && !recoveredOwnerSessionDuringSetup && state.Context.AuthAdapter is not null)
                {
                    recoveredOwnerSessionDuringSetup = true;
                    bool recovered = await state.Context.AuthAdapter
                        .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                    if (recovered && state.HasBudget(requiredRequests: 3))
                    {
                        baselineGet = await SendStepAsync(
                                state,
                                getNode.Endpoint,
                                getUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                jsonBody: null,
                                stepIndex: 0,
                                chainLabel: "OwnerCreate",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (baselineGet.IsSuccess)
                {
                    preparedTargets.Add(new C5PreparedTarget(
                        Family: flowGraph.Families.TryGetValue(getNode.ResourceFamily, out ResourceFamilyGroup? fam) ? fam : null,
                        Producer: null,
                        Target: getNode,
                        CreatedId: null,
                        SetupResult: baselineGet));
                }
            }
        }

        if (preparedTargets.Count == 0)
        {
            state.SetSkipReasonIfUnused("C5", "NoProtectedTargetForLiveRevoke");
            return false;
        }

        C5PreparedTarget primaryTarget = preparedTargets[0];
        string primaryTargetUrl = MaterializeRoute(primaryTarget.Target.Endpoint, primaryTarget.CreatedId);
        string? primaryTargetBody = RequiresRequestBody(primaryTarget.Target.Endpoint)
            ? BuildTransitionOrEmptyBodyJson(primaryTarget.Target.Endpoint)
            : null;

        // Pass 1 (Behavioral-First across ALL candidates):
        // Never stop early on a SQL jti write (for example a non-revocation logging endpoint) before probing all candidates.
        HashSet<string> baselineAuthReadTables = new(StringComparer.OrdinalIgnoreCase);
        List<C5ObservedCandidate> observedCandidates = [];
        ClassifiedEndpointNode? declaredFailedEndpoint = null;
        StepExecutionResult? declaredFailedResult = null;

        SecurityAuthEnvelope? currentOwnerEnvelope = null;
        string? currentAppliedAuthHeader = null;
        bool currentEnvelopeConfirmedValid = false;

        foreach ((ClassifiedEndpointNode revokeEndpoint, bool isDeclared) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int requiredRequests = currentEnvelopeConfirmedValid ? 2 : 3;
            if (!state.HasBudget(requiredRequests))
            {
                if (observedCandidates.Count == 0 && declaredFailedEndpoint is null)
                {
                    state.RecordBudgetExhausted(
                        "C5",
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        primaryTarget.Target.Endpoint.EndpointId,
                        $"ChainType=C5; Endpoints=[{revokeEndpoint.Endpoint.EndpointId},{primaryTarget.Target.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return true;
                }

                break;
            }

            if (currentOwnerEnvelope is null || !currentEnvelopeConfirmedValid)
            {
                currentOwnerEnvelope = await AuthenticatePersonaEnvelopeAsync(
                        state,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        primaryTarget.Target.Endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (currentOwnerEnvelope is null || !currentOwnerEnvelope.IsSupported)
                {
                    return false;
                }

                StepExecutionResult preRevokeProbe = await SendStepAsync(
                        state,
                        primaryTarget.Target.Endpoint,
                        primaryTargetUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        primaryTargetBody,
                        stepIndex: 0,
                        chainLabel: "PreRevokeConfirm",
                        cancellationToken,
                        envelopeOverride: currentOwnerEnvelope)
                    .ConfigureAwait(false);

                if (!preRevokeProbe.IsSuccess)
                {
                    if (preRevokeProbe.StatusCode == 401 && state.Context.AuthAdapter is not null)
                    {
                        bool recovered = await state.Context.AuthAdapter
                            .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                            .ConfigureAwait(false);
                        if (recovered && state.HasBudget(requiredRequests: 3))
                        {
                            currentOwnerEnvelope = await AuthenticatePersonaEnvelopeAsync(
                                    state,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    primaryTarget.Target.Endpoint,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (currentOwnerEnvelope is not null && currentOwnerEnvelope.IsSupported)
                            {
                                preRevokeProbe = await SendStepAsync(
                                        state,
                                        primaryTarget.Target.Endpoint,
                                        primaryTargetUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        primaryTargetBody,
                                        stepIndex: 0,
                                        chainLabel: "PreRevokeConfirm",
                                        cancellationToken,
                                        envelopeOverride: currentOwnerEnvelope)
                                    .ConfigureAwait(false);
                            }
                        }
                    }

                    if (!preRevokeProbe.IsSuccess)
                    {
                        continue;
                    }
                }

                CollectObservedReadTables(preRevokeProbe, baselineAuthReadTables);
                currentAppliedAuthHeader = preRevokeProbe.AppliedAuthorizationHeader;
                currentEnvelopeConfirmedValid = true;
            }

            string? extractedJti = !string.IsNullOrWhiteSpace(currentOwnerEnvelope?.TokenIdentifier)
                ? currentOwnerEnvelope.TokenIdentifier
                : ExtractJwtClaimValue(currentAppliedAuthHeader, "jti");

            string revokeUrl = MaterializeRoute(revokeEndpoint.Endpoint, extractedJti);
            bool allowGenericJtiFieldFallback = isDeclared || IsRevokeOrLogoutEndpoint(revokeEndpoint);
            string? revokeBody = BuildRevokeTokenBodyJson(revokeEndpoint.Endpoint, extractedJti, allowGenericJtiFieldFallback);

            StepExecutionResult revokeResult = await SendStepAsync(
                    state,
                    revokeEndpoint.Endpoint,
                    revokeUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    revokeBody,
                    stepIndex: 1,
                    chainLabel: "LiveTokenRevoke",
                    cancellationToken,
                    envelopeOverride: currentOwnerEnvelope)
                .ConfigureAwait(false);

            if (!revokeResult.IsSuccess)
            {
                if (isDeclared)
                {
                    declaredFailedEndpoint = revokeEndpoint;
                    declaredFailedResult = revokeResult;
                }

                continue;
            }

            // Immediately replay the EXACT SAME T_probe on the primary probe GET endpoint.
            StepExecutionResult primaryReplay = await SendStepAsync(
                    state,
                    primaryTarget.Target.Endpoint,
                    primaryTargetUrl,
                    SecurityPersonaDescriptor.RevokedToken,
                    primaryTargetBody,
                    stepIndex: 2,
                    chainLabel: "PostRevokeReplay",
                    cancellationToken,
                    envelopeOverride: currentOwnerEnvelope)
                .ConfigureAwait(false);

            CollectObservedReadTables(primaryReplay, baselineAuthReadTables);

            // Behavioral proof: replay flipped 2xx -> 401/403! Record Pass immediately (0 findings) and recover owner session.
            if (primaryReplay.StatusCode is 401 or 403)
            {
                state.C5ObservedLiveRevocationFlip = true;
                try
                {
                    await RecordLiveRevocationReplayOutcomesAsync(
                            preparedTargets,
                            revokeEndpoint,
                            revokeResult,
                            currentOwnerEnvelope,
                            primaryReplay,
                            proofSource: isDeclared
                                ? SecurityFlowInferenceSources.DeclaredRequirement
                                : SecurityFlowInferenceSources.ObservedRuntime,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (state.Context.AuthAdapter is not null)
                    {
                        _ = await state.Context.AuthAdapter
                            .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                return true;
            }

            currentEnvelopeConfirmedValid = primaryReplay.IsSuccess;
            HashSet<string> writtenJtiTables = GetJtiWrittenTables(revokeResult, extractedJti);
            observedCandidates.Add(new C5ObservedCandidate(
                revokeEndpoint,
                isDeclared,
                revokeResult,
                primaryReplay,
                currentOwnerEnvelope,
                writtenJtiTables));
        }

        // Pass 2: ZERO candidates flipped 2xx -> 401/403.
        // Case A (Explicitly Declared TokenRevocationEndpointId): emit ConfirmedFail / Critical (DeclaredRequirement).
        C5ObservedCandidate? declaredBypass = observedCandidates
            .FirstOrDefault(static c => c.IsDeclared && c.PrimaryReplay.IsSuccess);
        if (declaredBypass is not null)
        {
            try
            {
                await RecordLiveRevocationReplayOutcomesAsync(
                        preparedTargets,
                        declaredBypass.Endpoint,
                        declaredBypass.RevokeResult,
                        declaredBypass.OwnerEnvelope,
                        declaredBypass.PrimaryReplay,
                        proofSource: SecurityFlowInferenceSources.DeclaredRequirement,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (state.Context.AuthAdapter is not null)
                {
                    _ = await state.Context.AuthAdapter
                        .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            return true;
        }

        if (declaredFailedEndpoint is not null && declaredFailedResult is not null)
        {
            foreach (C5PreparedTarget target in preparedTargets)
            {
                state.RecordChainAttempt("C5");
                string producerPrefix = target.Producer is not null ? $"{target.Producer.Endpoint.EndpointId}," : string.Empty;
                state.RecordChainOutcome(
                    "C5",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.RevokedToken,
                    target.Target.Endpoint.EndpointId,
                    "NotEvaluated",
                    declaredFailedResult.StatusCode,
                    "LiveRevokeEndpointFailed",
                    $"ChainType=C5; Endpoints=[{producerPrefix}{declaredFailedEndpoint.Endpoint.EndpointId},{target.Target.Endpoint.EndpointId}]; StopStep=LiveTokenRevoke; EntityId={target.CreatedId ?? "none"}; ObservationSource=None; Law=Law2; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}");
            }

            return true;
        }

        // Case B (Z2 — Undeclared SQL Read+Write Table Match Is Hint Only, NEVER Critical):
        // When TokenRevocationEndpointId is NOT declared, reading + writing the same jti table (e.g. an activity/session table)
        // is NOT proof of a token revocation bypass. Never emit Critical without explicit declaration!
        List<string> candidateHintReadWriteTables = observedCandidates
            .Where(static c => c.PrimaryReplay.IsSuccess && c.WrittenJtiTables.Count > 0)
            .SelectMany(c => c.WrittenJtiTables.Where(baselineAuthReadTables.Contains))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        string hintReadWriteSummary = candidateHintReadWriteTables.Count > 0
            ? string.Join(",", candidateHintReadWriteTables)
            : "none";

        // If static RevokedToken persona is pre-registered in store, allow proven static fallback;
        // otherwise record NotEvaluated: RevocationNotProven with 0 Critical findings.
        if (state.Context.AuthAdapter is not null
            && state.Context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken))
        {
            SecurityAuthEnvelope? staticProbe = await AuthenticatePersonaEnvelopeAsync(
                    state,
                    SecurityPersonaDescriptor.RevokedToken,
                    primaryTarget.Target.Endpoint,
                    cancellationToken)
                .ConfigureAwait(false);
            if (staticProbe is { IsSupported: true, RevocationRegisteredInStore: true })
            {
                return false;
            }
        }

        List<string> unverifiedJtiWriters = observedCandidates
            .Where(static c => c.WrittenJtiTables.Count > 0)
            .Select(static c => $"{c.Endpoint.Endpoint.EndpointId}->{string.Join("|", c.WrittenJtiTables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase))}")
            .ToList();
        string unverifiedWritersSummary = unverifiedJtiWriters.Count > 0
            ? string.Join(",", unverifiedJtiWriters)
            : "none";
        string authReadSummary = baselineAuthReadTables.Count > 0
            ? string.Join(",", baselineAuthReadTables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase))
            : "none";

        state.RecordChainAttempt("C5");
        state.RecordChainOutcome(
            "C5",
            completed: false,
            MSecurityRuleIds.MSEC303,
            SecurityPersonaDescriptor.RevokedToken,
            primaryTarget.Target.Endpoint.EndpointId,
            "NotEvaluated",
            0,
            "RevocationNotProven",
            $"ChainType=C5; Endpoints=[{primaryTarget.Target.Endpoint.EndpointId}]; StopStep=RevocationProofGate; EntityId={primaryTarget.CreatedId ?? "none"}; ObservationSource=None; Law=Law2; DeclaredTokenRevocationEndpoint=False; CandidateHintReadWriteTables=[{hintReadWriteSummary}]; ProbedCandidates={observedCandidates.Count}; UnverifiedJtiWriters=[{unverifiedWritersSummary}]; AuthReadTables=[{authReadSummary}]; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
        return true;
    }

    private async Task RecordLiveRevocationReplayOutcomesAsync(
        IReadOnlyList<C5PreparedTarget> preparedTargets,
        ClassifiedEndpointNode revokeEndpoint,
        StepExecutionResult revokeResult,
        SecurityAuthEnvelope? revokedOwnerEnvelope,
        StepExecutionResult primaryReplay,
        string proofSource,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < preparedTargets.Count; i++)
        {
            C5PreparedTarget target = preparedTargets[i];
            cancellationToken.ThrowIfCancellationRequested();

            StepExecutionResult replayResult;
            if (i == 0)
            {
                replayResult = primaryReplay;
            }
            else
            {
                if (!state.HasBudget(requiredRequests: 1))
                {
                    state.RecordBudgetExhausted(
                        "C5",
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Target.Endpoint.EndpointId,
                        $"ChainType=C5; Endpoints=[{revokeEndpoint.Endpoint.EndpointId},{target.Target.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                string targetUrl = MaterializeRoute(target.Target.Endpoint, target.CreatedId);
                string? targetBody = RequiresRequestBody(target.Target.Endpoint)
                    ? BuildTransitionOrEmptyBodyJson(target.Target.Endpoint)
                    : null;
                replayResult = await SendStepAsync(
                        state,
                        target.Target.Endpoint,
                        targetUrl,
                        SecurityPersonaDescriptor.RevokedToken,
                        targetBody,
                        stepIndex: 2,
                        chainLabel: "PostRevokeReplay",
                        cancellationToken,
                        envelopeOverride: revokedOwnerEnvelope)
                    .ConfigureAwait(false);
            }

            state.RecordChainAttempt("C5");
            string producerPrefix = target.Producer is not null ? $"{target.Producer.Endpoint.EndpointId}," : string.Empty;
            string endpointsList = $"[{producerPrefix}{revokeEndpoint.Endpoint.EndpointId},{target.Target.Endpoint.EndpointId}]";

            FlowEntityRowSnapshot ownerSnapshot = target.Family is not null && !string.IsNullOrWhiteSpace(target.CreatedId)
                ? await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        target.CreatedId,
                        target.Family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(target.Family, target.SetupResult),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false)
                : new FlowEntityRowSnapshot(
                    Found: false,
                    ObservationSource: "Unobservable",
                    TableName: null,
                    EntityTypeName: null,
                    KeyValue: target.CreatedId,
                    ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

            bool isViolation;
            string lawEvidence;
            string passOutcome;
            string passReason;

            if (replayResult.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(replayResult.StatusCode))
            {
                isViolation = false;
                lawEvidence = $"TransientRejection(HTTP {replayResult.StatusCode}); ObservedStatus={replayResult.StatusCode}";
                passOutcome = "NotEvaluated";
                passReason = "TransientRejection";
            }
            else if (replayResult.StatusCode is 401 or 403 || !replayResult.IsSuccess)
            {
                isViolation = false;
                lawEvidence = $"ReplayRejected(HTTP {replayResult.StatusCode})";
                passOutcome = "Pass";
                passReason = "LiveMidFlowRevocationEnforced";
            }
            else if (!string.IsNullOrWhiteSpace(target.CreatedId))
            {
                bool isIdScopedRead = IsIdScopedReadRequest(target.Target.Endpoint, replayResult.Record.RequestUri, target.CreatedId);
                IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null;
                if (replayResult.IsSuccess && !isIdScopedRead)
                {
                    returnedElementSnapshots = await FlowDataStateOracle
                        .CaptureReturnedCollectionElementSnapshotsAsync(
                            state.Context.HostContext.Services,
                            replayResult.ResponseBody,
                            target.Family?.ResourceFamily ?? target.Target.ResourceFamily,
                            ownerSnapshot: ownerSnapshot,
                            targetEntityId: target.CreatedId,
                            logger: state.Logger,
                            cancellationToken: cancellationToken,
                            observedSqlTables: state.MergeObservedTables(target.Family, replayResult, [target.SetupResult]),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);
                }

                state.TryGetOwnerCreatedBaselineRow(
                    target.Family?.ResourceFamily ?? target.Target.ResourceFamily,
                    out _,
                    out FlowEntityRowSnapshot? c5OwnerCreatedBaseline);
                FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                    replayResult.IsSuccess,
                    replayResult.ResponseBody,
                    ownerSnapshot,
                    target.CreatedId,
                    isIdScopedRead: isIdScopedRead,
                    restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(target.CreatedId),
                    victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(target.CreatedId),
                    returnedElementSnapshots: returnedElementSnapshots,
                    isDeclaredSharedTenantResource: target.Family is not null && state.IsDeclaredSharedTenantResource(target.Family),
                    ownerCreatedBaselineSnapshot: c5OwnerCreatedBaseline);
                isViolation = law2.Verdict is "ConfirmedFail" or "SuspectedFail";
                lawEvidence = law2.Evidence;
                passOutcome = law2.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                passReason = law2.Reason;
            }
            else
            {
                isViolation = replayResult.IsSuccess;
                lawEvidence = $"ReplayAccepted(HTTP {replayResult.StatusCode})";
                passOutcome = "NotEvaluated";
                passReason = "ReplayNotConclusive";
            }

            if (!isViolation)
            {
                state.RecordChainOutcome(
                    "C5",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.RevokedToken,
                    target.Target.Endpoint.EndpointId,
                    passOutcome,
                    replayResult.StatusCode,
                    passReason,
                    $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeReplay; EntityId={target.CreatedId ?? "none"}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {lawEvidence}; InferenceSource={proofSource}");
                continue;
            }

            List<SecurityFlowStepRecord> steps = [target.SetupResult.Record, revokeResult.Record, replayResult.Record];
            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    requiredLabels: [target.SetupResult.Record.ChainLabel ?? "OwnerCreate", "LiveTokenRevoke", "PostRevokeReplay"],
                    cancellationToken)
                .ConfigureAwait(false);

            string familyLabel = target.Family?.ResourceFamily ?? target.Target.ResourceFamily;
            string chainName = $"C5:LiveMidFlowRevoke:{familyLabel}:{target.Target.Endpoint.EndpointId}";
            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = chainName,
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = target.Target.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = minimal
            });

            state.AddFindingIfUnique(
                dedupKey: $"C5|{target.Target.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API2:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-613",
                    EndpointId = target.Target.Endpoint.EndpointId,
                    LocationType = target.Target.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = target.Target.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Live mid-flow token revocation bypass on '{target.Target.Endpoint.EndpointId}': token revoked via '{revokeEndpoint.Endpoint.EndpointId}' (HTTP {revokeResult.StatusCode}) was still accepted with HTTP {replayResult.StatusCode}.",
                    Evidence = $"{lawEvidence}; InferenceSource={proofSource}; {FormatStepChainEvidence(minimal)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

            state.RecordChainOutcome(
                "C5",
                completed: true,
                MSecurityRuleIds.MSEC303,
                SecurityPersonaDescriptor.RevokedToken,
                target.Target.Endpoint.EndpointId,
                "Fail",
                replayResult.StatusCode,
                "LiveMidFlowTokenRevocationBypass",
                $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeReplay; EntityId={target.CreatedId ?? "none"}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {lawEvidence}; InferenceSource={proofSource}");
        }
    }

    private async Task ExecuteStaticRevokedPersonaFallbackC5Async(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        // Strict Revocation Proof Gate: authenticate RevokedToken once first and verify RevocationRegisteredInStore == true
        // before emitting any finding. If revocation is NOT proven in store, record NotEvaluated: RevocationNotProven and emit 0 findings.
        ClassifiedEndpointNode? sampleProtectedTarget = flowGraph.Nodes
            .FirstOrDefault(static n => !n.Endpoint.EndpointAuth.HasAllowAnonymous && !n.Endpoint.EndpointAuth.HasPublicEndpointAttribute);
        if (sampleProtectedTarget is null)
        {
            state.SetSkipReasonIfUnused("C5", "NoProtectedTargetForStaticRevoke");
            return;
        }

        SecurityAuthEnvelope? probeRevokedEnvelope = await AuthenticatePersonaEnvelopeAsync(
                state,
                SecurityPersonaDescriptor.RevokedToken,
                sampleProtectedTarget.Endpoint,
                cancellationToken)
            .ConfigureAwait(false);

        if (probeRevokedEnvelope is null || !probeRevokedEnvelope.IsSupported)
        {
            state.RecordChainAttempt("C5");
            state.RecordChainOutcome(
                "C5",
                completed: false,
                MSecurityRuleIds.MSEC303,
                SecurityPersonaDescriptor.RevokedToken,
                sampleProtectedTarget.Endpoint.EndpointId,
                "NotEvaluated",
                0,
                "StaticRevokedTokenPersonaUnsupported",
                $"ChainType=C5; Endpoints=[{sampleProtectedTarget.Endpoint.EndpointId}]; StopStep=RevocationProofGate; EntityId=none; ObservationSource=None; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
            return;
        }

        if (!probeRevokedEnvelope.RevocationRegisteredInStore)
        {
            state.RecordChainAttempt("C5");
            state.RecordChainOutcome(
                "C5",
                completed: false,
                MSecurityRuleIds.MSEC303,
                SecurityPersonaDescriptor.RevokedToken,
                sampleProtectedTarget.Endpoint.EndpointId,
                "NotEvaluated",
                0,
                "RevocationNotProven",
                $"ChainType=C5; Endpoints=[{sampleProtectedTarget.Endpoint.EndpointId}]; StopStep=RevocationProofGate; EntityId=none; ObservationSource=None; RevocationRegisteredInStore=False; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count == 0)
            {
                continue;
            }

            List<ClassifiedEndpointNode> postRevokeTargets = [
                .. family.Readers.Where(static r => !r.Endpoint.EndpointAuth.HasAllowAnonymous && !r.Endpoint.EndpointAuth.HasPublicEndpointAttribute),
                .. family.Transitions.Where(static t => !t.Endpoint.EndpointAuth.HasAllowAnonymous && !t.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
            ];

            if (postRevokeTargets.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = SelectPrimaryProducer(family);
            if (!state.HasBudget(requiredRequests: 2))
            {
                state.RecordBudgetExhausted(
                    "C5",
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.RevokedToken,
                    postRevokeTargets[0].Endpoint.EndpointId,
                    $"ChainType=C5; Endpoints=[{producer.Endpoint.EndpointId},{postRevokeTargets[0].Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return;
            }

            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
            (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                await SendProducerCreateWithTagFallbackAsync(
                        state,
                        producer.Endpoint,
                        createUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        stepIndex: 0,
                        chainLabel: "OwnerCreate",
                        cancellationToken)
                    .ConfigureAwait(false);

            if (!createResult.IsSuccess)
            {
                continue;
            }

            string? createdId = await ResolveCreatedEntityIdAsync(
                    family,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createResult,
                    createBody,
                    preKnownIds,
                    beforeTableKeys,
                    state,
                    cancellationToken,
                    createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                .ConfigureAwait(false);

            foreach (ClassifiedEndpointNode target in postRevokeTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 1))
                {
                    state.RecordBudgetExhausted(
                        "C5",
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        $"ChainType=C5; Endpoints=[{producer.Endpoint.EndpointId},{target.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                SecurityAuthEnvelope? targetRevokedEnvelope = await AuthenticatePersonaEnvelopeAsync(
                        state,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);

                state.RecordChainAttempt("C5");
                string endpointsList = $"[{producer.Endpoint.EndpointId},{target.Endpoint.EndpointId}]";

                if (targetRevokedEnvelope is null || !targetRevokedEnvelope.IsSupported)
                {
                    state.RecordChainOutcome(
                        "C5",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        "NotEvaluated",
                        0,
                        "StaticRevokedTokenPersonaUnsupported",
                        $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeAccess; EntityId={createdId ?? "none"}; ObservationSource=None");
                    continue;
                }

                if (!targetRevokedEnvelope.RevocationRegisteredInStore)
                {
                    state.RecordChainOutcome(
                        "C5",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        "NotEvaluated",
                        0,
                        "RevocationNotProven",
                        $"ChainType=C5; Endpoints={endpointsList}; StopStep=RevocationProofGate; EntityId={createdId ?? "none"}; ObservationSource=None; RevocationRegisteredInStore=False; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    continue;
                }

                string targetUrl = MaterializeRoute(target.Endpoint, createdId);
                string? targetBody = RequiresRequestBody(target.Endpoint)
                    ? BuildTransitionOrEmptyBodyJson(target.Endpoint)
                    : null;

                StepExecutionResult revokedResult = await SendStepAsync(
                        state,
                        target.Endpoint,
                        targetUrl,
                        SecurityPersonaDescriptor.RevokedToken,
                        targetBody,
                        stepIndex: 1,
                        chainLabel: "PostRevokeAccess",
                        cancellationToken,
                        envelopeOverride: targetRevokedEnvelope)
                    .ConfigureAwait(false);

                if (revokedResult.SkippedUnsupported)
                {
                    state.RecordChainOutcome(
                        "C5",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        "NotEvaluated",
                        0,
                        "StaticRevokedTokenPersonaUnsupported",
                        $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeAccess; EntityId={createdId ?? "none"}; ObservationSource=None");
                    continue;
                }

                if (revokedResult.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(revokedResult.StatusCode))
                {
                    state.RecordChainOutcome(
                        "C5",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        "NotEvaluated",
                        revokedResult.StatusCode,
                        "TransientRejection",
                        $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeAccess; EntityId={createdId ?? "none"}; ObservedStatus={revokedResult.StatusCode}; ObservationSource=None; Law=Law2; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    continue;
                }

                if (!revokedResult.IsSuccess)
                {
                    state.RecordChainOutcome(
                        "C5",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        SecurityPersonaDescriptor.RevokedToken,
                        target.Endpoint.EndpointId,
                        "Pass",
                        revokedResult.StatusCode,
                        "StaticRevokedTokenPersonaFallback",
                        $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeAccess; EntityId={createdId ?? "none"}; ObservationSource=None; Law=Law2; RevocationRegisteredInStore=True; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    continue;
                }

                List<SecurityFlowStepRecord> steps = [createResult.Record, revokedResult.Record];
                IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                        steps,
                        requiredLabels: ["OwnerCreate", "PostRevokeAccess"],
                        cancellationToken)
                    .ConfigureAwait(false);

                string chainName = $"C5:PostRevokeWindow:{family.ResourceFamily}:{target.Endpoint.EndpointId}";
                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = chainName,
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = target.Endpoint.EndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimal
                });

                state.AddFindingIfUnique(
                    dedupKey: $"C5|{target.Endpoint.EndpointId}",
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC303,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-613",
                        EndpointId = target.Endpoint.EndpointId,
                        LocationType = target.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = target.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Post-revoke token replay accepted on '{target.Endpoint.EndpointId}': HTTP {revokedResult.StatusCode} returned for store-proven RevokedToken persona.",
                        Evidence = $"StaticRevokedTokenPersonaFallback; RevocationRegisteredInStore=True; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}; {FormatStepChainEvidence(minimal)}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });

                state.RecordChainOutcome(
                    "C5",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.RevokedToken,
                    target.Endpoint.EndpointId,
                    "Fail",
                    revokedResult.StatusCode,
                    "StaticRevokedTokenPersonaFallback",
                    $"ChainType=C5; Endpoints={endpointsList}; StopStep=PostRevokeAccess; EntityId={createdId ?? "none"}; ObservationSource=None; Law=Law2; RevocationRegisteredInStore=True; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
            }
        }
    }

    // =========================================================================
    // C6: Cross-Endpoint Concurrent Race — 5xx Crash OR Final DB State Invariant
    // =========================================================================
    private async Task ExecuteChainC6CrossEndpointConcurrentRaceAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C6", "MaxFlowDepthTooLow");
            return;
        }

        bool sawCandidateFamily = false;

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count == 0 || family.Mutators.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = SelectPrimaryProducer(family);
            List<ClassifiedEndpointNode> familyTransitions = ResolveFamilyTransitions(family, producer);
            if (familyTransitions.Count == 0)
            {
                continue;
            }

            sawCandidateFamily = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C6",
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    family.Mutators[0].Endpoint.EndpointId,
                    $"ChainType=C6; Endpoints=[{producer.Endpoint.EndpointId},{familyTransitions[0].Endpoint.EndpointId},{family.Mutators[0].Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return;
            }

            ClassifiedEndpointNode transition = familyTransitions[0];
            ClassifiedEndpointNode mutator = family.Mutators[0];
            string endpointsList = $"[{producer.Endpoint.EndpointId},{transition.Endpoint.EndpointId},{mutator.Endpoint.EndpointId}]";

            state.RecordChainAttempt("C6");

            // Step 1 (X2): Observe Transition State Delta on a dedicated control entity before the race
            // so state detection works for ANY column name (Status, Phase, IsLocked, IsClosed, ...) and ANY value.
            IReadOnlyList<ObservedTransitionColumnDelta> observedTransitionColumns = [];
            bool observedTransitionSoftDeleted = false;
            bool ctrlTransitionSucceeded = false;

            if (state.HasBudget(requiredRequests: 5))
            {
                IReadOnlyList<string> ctrlPreKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                HashSet<string>? ctrlBeforeTableKeys = await CaptureTablePrimaryKeysAsync(
                        state.Context.HostContext.Services,
                        family,
                        state.ResourceTableMappings,
                        state.Logger,
                        cancellationToken,
                        observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                    .ConfigureAwait(false);
                string ctrlCreateUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
                (StepExecutionResult ctrlCreateResult, string? ctrlCreateBody, ProducerTagMode ctrlCreateTagMode) =
                    await SendProducerCreateWithTagFallbackAsync(
                            state,
                            producer.Endpoint,
                            ctrlCreateUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "RaceControlCreate",
                            cancellationToken)
                        .ConfigureAwait(false);

                if (ctrlCreateResult.IsSuccess)
                {
                    string? ctrlId = await ResolveCreatedEntityIdAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            ctrlCreateResult,
                            ctrlCreateBody,
                            ctrlPreKnownIds,
                            ctrlBeforeTableKeys,
                            state,
                            cancellationToken,
                            createdWithoutUniqueTag: ctrlCreateTagMode == ProducerTagMode.Untagged)
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(ctrlId))
                    {
                        FlowEntityRowSnapshot ctrlBefore = await FlowDataStateOracle
                            .CaptureEntityRowSnapshotAsync(
                                state.Context.HostContext.Services,
                                ctrlId,
                                family.ResourceFamily,
                                state.Logger,
                                cancellationToken,
                                observedSqlTables: state.MergeObservedTables(family, ctrlCreateResult),
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);

                        string ctrlTransitionUrl = MaterializeRoute(transition.Endpoint, ctrlId);
                        string? ctrlTransitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                        StepExecutionResult ctrlTransitionResult = await SendStepAsync(
                                state,
                                transition.Endpoint,
                                ctrlTransitionUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                ctrlTransitionBody,
                                stepIndex: 1,
                                chainLabel: "RaceControlTransition",
                                cancellationToken)
                            .ConfigureAwait(false);
                        ctrlTransitionSucceeded = ctrlTransitionResult.IsSuccess;

                        if (ctrlTransitionResult.IsSuccess)
                        {
                            FlowEntityRowSnapshot ctrlAfter = await FlowDataStateOracle
                                .CaptureEntityRowSnapshotAsync(
                                    state.Context.HostContext.Services,
                                    ctrlId,
                                    family.ResourceFamily,
                                    state.Logger,
                                    cancellationToken,
                                    observedSqlTables: state.MergeObservedTables(family, ctrlTransitionResult, [ctrlCreateResult]),
                                    explicitTableMappings: state.ResourceTableMappings)
                                .ConfigureAwait(false);

                            (observedTransitionColumns, observedTransitionSoftDeleted) =
                                ComputeObservedTransitionStateDelta(ctrlBefore, ctrlAfter);
                        }
                    }
                }
            }

            // Step 2: Create a fresh race entity and execute Transition + Mutator concurrently.
            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
            (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                await SendProducerCreateWithTagFallbackAsync(
                        state,
                        producer.Endpoint,
                        createUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        stepIndex: 0,
                        chainLabel: "RaceSetupCreate",
                        cancellationToken)
                    .ConfigureAwait(false);

            if (!createResult.IsSuccess)
            {
                state.RecordChainOutcome(
                    "C6",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    createResult.StatusCode,
                    "RaceSetupCreateFailed",
                    $"ChainType=C6; Endpoints={endpointsList}; StopStep=RaceSetupCreate; EntityId=none; ObservationSource=None; Law=Law4");
                continue;
            }

            string? createdId = await ResolveCreatedEntityIdAsync(
                    family,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createResult,
                    createBody,
                    preKnownIds,
                    beforeTableKeys,
                    state,
                    cancellationToken,
                    createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(createdId))
            {
                state.RecordChainOutcome(
                    "C6",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    createResult.StatusCode,
                    "EntityIdUnresolved",
                    $"ChainType=C6; Endpoints={endpointsList}; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law4");
                continue;
            }

            FlowEntityRowSnapshot beforeRaceSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    createdId,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, createResult),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            async Task<(StepExecutionResult Transition, StepExecutionResult Mutate, FlowEntityRowSnapshot After, FlowDataDelta Delta, IReadOnlyList<string> MutatedFields)> RunSimultaneousRaceAttemptAsync(
                SimulationExecutionState execState,
                ResourceFamilyGroup resourceFamily,
                ClassifiedEndpointNode transitionNode,
                ClassifiedEndpointNode mutatorNode,
                string entityId,
                StepExecutionResult setupCreate,
                FlowEntityRowSnapshot preSnapshot,
                CancellationToken ct)
            {
                TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                string transUrl = MaterializeRoute(transitionNode.Endpoint, entityId);
                string? transBody = BuildTransitionOrEmptyBodyJson(transitionNode.Endpoint);
                string mutUrl = MaterializeRoute(mutatorNode.Endpoint, entityId);
                (string mutBody, IReadOnlyList<string> mutFields) = BuildPostTransitionMutationBodyJson(mutatorNode.Endpoint, entityId, beforeSnapshot: preSnapshot);

                Task<StepExecutionResult> tTask = Task.Run(async () =>
                {
                    await gate.Task.ConfigureAwait(false);
                    return await SendStepAsync(
                            execState,
                            transitionNode.Endpoint,
                            transUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            transBody,
                            stepIndex: 1,
                            chainLabel: "ConcurrentTransition",
                            ct)
                        .ConfigureAwait(false);
                }, ct);

                Task<StepExecutionResult> mTask = Task.Run(async () =>
                {
                    await gate.Task.ConfigureAwait(false);
                    // Tiny 5ms stagger lets transition enter its critical section first so concurrent race ordering is deterministic.
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    return await SendStepAsync(
                            execState,
                            mutatorNode.Endpoint,
                            mutUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            mutBody,
                            stepIndex: 2,
                            chainLabel: "ConcurrentMutate",
                            ct)
                        .ConfigureAwait(false);
                }, ct);

                gate.TrySetResult(true);
                StepExecutionResult[] results = await Task.WhenAll(tTask, mTask).ConfigureAwait(false);
                List<MeshHttpCallRecord> peers = [.. results[0].PeerCalls, .. results[1].PeerCalls];
                FlowEntityRowSnapshot postSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        execState.Context.HostContext.Services,
                        entityId,
                        resourceFamily.ResourceFamily,
                        execState.Logger,
                        ct,
                        observedSqlTables: execState.MergeObservedTables(resourceFamily, results[0], [results[1], setupCreate]),
                        explicitTableMappings: execState.ResourceTableMappings)
                    .ConfigureAwait(false);

                FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(preSnapshot, postSnapshot, peers, entityId);
                return (results[0], results[1], postSnapshot, delta, mutFields);
            }

            (StepExecutionResult raceTransition, StepExecutionResult raceMutate, FlowEntityRowSnapshot afterRaceSnapshot, FlowDataDelta raceDelta, IReadOnlyList<string> mutatedFields) =
                await RunSimultaneousRaceAttemptAsync(
                        state,
                        family,
                        transition,
                        mutator,
                        createdId,
                        createResult,
                        beforeRaceSnapshot,
                        cancellationToken)
                    .ConfigureAwait(false);

            static bool IsMutatorStrictlyBeforeTransition(
                StepExecutionResult trans,
                StepExecutionResult mut,
                string? tableName,
                string entityId)
            {
                IReadOnlyList<PeerSqlWriteEventRecord> tEvents = CollectMutationWriteEvents(trans.PeerCalls, trans.LocalSqlWriteEvents, tableName, entityId);
                IReadOnlyList<PeerSqlWriteEventRecord> mEvents = CollectMutationWriteEvents(mut.PeerCalls, mut.LocalSqlWriteEvents, tableName, entityId);
                long maxTransSeq = tEvents.Count > 0 ? tEvents.Max(static e => e.SequenceNumber) : 0;
                long maxMutSeq = mEvents.Count > 0 ? mEvents.Max(static e => e.SequenceNumber) : 0;
                return maxTransSeq > 0 && maxMutSeq > 0 && maxMutSeq < maxTransSeq;
            }

            // If attempt 1 serialized cleanly (one succeeded, one rejected), both succeeded with mutate
            // committing slightly before transition due to scheduling jitter, OR either branch was
            // desynchronized by a transient 429/5xx retry backoff, run one confirmation race on a fresh
            // entity so scheduling jitter or rate-limit backoff cannot mask a real TOCTOU race.
            bool attempt1Desynchronized = raceTransition.TransientRetryCount > 0 || raceMutate.TransientRetryCount > 0;
            bool attempt1NeedsConfirmation = attempt1Desynchronized
                || raceTransition.IsSuccess != raceMutate.IsSuccess
                || (raceTransition.IsSuccess
                    && raceMutate.IsSuccess
                    && IsMutatorStrictlyBeforeTransition(
                        raceTransition,
                        raceMutate,
                        afterRaceSnapshot.TableName ?? beforeRaceSnapshot.TableName,
                        createdId));

            if (attempt1NeedsConfirmation && state.HasBudget(3))
            {
                if (attempt1Desynchronized)
                {
                    await Task.Delay(1050, cancellationToken).ConfigureAwait(false);
                }

                (string? retryId, StepExecutionResult? retryCreate, _, _) = await AcquireEntityForPersonaAsync(
                        family,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        state,
                        cancellationToken,
                        forceFreshCreate: true)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(retryId) && retryCreate is not null)
                {
                    FlowEntityRowSnapshot retryBefore = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            retryId,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: state.MergeObservedTables(family, retryCreate),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    (StepExecutionResult retryTrans, StepExecutionResult retryMut, FlowEntityRowSnapshot retryAfter, FlowDataDelta retryDelta, IReadOnlyList<string> retryFields) =
                        await RunSimultaneousRaceAttemptAsync(
                                state,
                                family,
                                transition,
                                mutator,
                                retryId,
                                retryCreate,
                                retryBefore,
                                cancellationToken)
                            .ConfigureAwait(false);

                    bool retryCaughtRace = retryTrans.IsSuccess
                        && retryMut.IsSuccess
                        && !IsMutatorStrictlyBeforeTransition(
                            retryTrans,
                            retryMut,
                            retryAfter.TableName ?? retryBefore.TableName,
                            retryId);
                    bool retrySynchronizedReplacement = attempt1Desynchronized
                        && retryTrans.TransientRetryCount == 0
                        && retryMut.TransientRetryCount == 0;

                    if (retryCaughtRace || retrySynchronizedReplacement)
                    {
                        createdId = retryId;
                        createResult = retryCreate;
                        beforeRaceSnapshot = retryBefore;
                        raceTransition = retryTrans;
                        raceMutate = retryMut;
                        afterRaceSnapshot = retryAfter;
                        raceDelta = retryDelta;
                        mutatedFields = retryFields;
                    }
                }
            }

            string? transitionDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceTransition.ProbeId);
            string? mutateDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceMutate.ProbeId);
            IConfiguration? configuration = state.Context.HostContext.Services.GetService<IConfiguration>();

            bool transitionCrashed = IsGenuineApplicationCrash5xx(raceTransition, transitionDiag, configuration);
            bool mutateCrashed = IsGenuineApplicationCrash5xx(raceMutate, mutateDiag, configuration);

            bool finalDesynchronizedByRetry = (raceTransition.TransientRetryCount > 0 || raceMutate.TransientRetryCount > 0)
                && !(raceTransition.IsSuccess && raceMutate.IsSuccess);
            if (raceTransition.IsTransientRejection
                || raceMutate.IsTransientRejection
                || FlowDataStateOracle.IsTransientRejectionStatus(raceTransition.StatusCode)
                || FlowDataStateOracle.IsTransientRejectionStatus(raceMutate.StatusCode)
                || finalDesynchronizedByRetry)
            {
                int observedTransientStatus = FlowDataStateOracle.IsTransientRejectionStatus(raceMutate.StatusCode)
                    ? raceMutate.StatusCode
                    : (FlowDataStateOracle.IsTransientRejectionStatus(raceTransition.StatusCode)
                        ? raceTransition.StatusCode
                        : StatusCodes.Status429TooManyRequests);
                state.RecordChainOutcome(
                    "C6",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    observedTransientStatus,
                    "TransientRejection",
                    $"ChainType=C6; Endpoints={endpointsList}; StopStep=ConcurrentRace; EntityId={createdId}; ObservedStatus={observedTransientStatus}; DesynchronizedByTransientRetry={finalDesynchronizedByRetry}; TransitionRetries={raceTransition.TransientRetryCount}; MutateRetries={raceMutate.TransientRetryCount}; ObservationSource={raceDelta.ObservationSource}; Law=Law4; TransitionStatus={raceTransition.StatusCode}; MutateStatus={raceMutate.StatusCode}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                continue;
            }

            // W1 honesty check when exactly one concurrent operation was rejected (neither crashed).
            bool? rejectionHonestyPassed = null;
            string? rejectionHonestyReason = null;
            if (!transitionCrashed && !mutateCrashed && (raceTransition.IsSuccess != raceMutate.IsSuccess))
            {
                if (raceTransition.IsSuccess && !raceMutate.IsSuccess)
                {
                    AttackRejectionHonesty mutateHonesty = await VerifyAttackRejectionHonestyAsync(
                            state,
                            mutator.Endpoint,
                            raceMutate,
                            controlCacheSuffix: "C6|PreTransition",
                            ownerControlExecutor: async ct =>
                            {
                                (string? disposableId, _, _, _) = await AcquireEntityForPersonaAsync(
                                        family,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        state,
                                        ct,
                                        forceFreshCreate: true)
                                    .ConfigureAwait(false);
                                if (string.IsNullOrWhiteSpace(disposableId) || !state.HasBudget(1))
                                {
                                    return null;
                                }

                                string ctrlMutUrl = MaterializeRoute(mutator.Endpoint, disposableId);
                                (string ctrlMutBody, _) = BuildPostTransitionMutationBodyJson(mutator.Endpoint, disposableId);
                                return await SendStepAsync(
                                        state,
                                        mutator.Endpoint,
                                        ctrlMutUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        ctrlMutBody,
                                        stepIndex: 0,
                                        chainLabel: "OwnerControlC6PreTransition",
                                        ct)
                                    .ConfigureAwait(false);
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    bool isHttpAuth = mutateHonesty.IsExplicitAuthRejection
                        && !string.Equals(mutateHonesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                    rejectionHonestyPassed = isHttpAuth || mutateHonesty.OwnerControlSucceeded;
                    rejectionHonestyReason = mutateHonesty.RejectionReason;
                }
                else
                {
                    if (ctrlTransitionSucceeded)
                    {
                        rejectionHonestyPassed = true;
                        rejectionHonestyReason = ExtractRejectionReason(raceTransition);
                    }
                    else
                    {
                        AttackRejectionHonesty transHonesty = await VerifyAttackRejectionHonestyAsync(
                                state,
                                transition.Endpoint,
                                raceTransition,
                                controlCacheSuffix: "C6|Transition",
                                ownerControlExecutor: async ct =>
                                {
                                    (string? disposableId, _, _, _) = await AcquireEntityForPersonaAsync(
                                            family,
                                            SecurityPersonaDescriptor.AuthorizedOwner,
                                            state,
                                            ct,
                                            forceFreshCreate: true)
                                        .ConfigureAwait(false);
                                    if (string.IsNullOrWhiteSpace(disposableId) || !state.HasBudget(1))
                                    {
                                        return null;
                                    }

                                    string ctrlTransUrl = MaterializeRoute(transition.Endpoint, disposableId);
                                    string? ctrlTransBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                                    return await SendStepAsync(
                                            state,
                                            transition.Endpoint,
                                            ctrlTransUrl,
                                            SecurityPersonaDescriptor.AuthorizedOwner,
                                            ctrlTransBody,
                                            stepIndex: 0,
                                            chainLabel: "OwnerControlC6Transition",
                                            ct)
                                        .ConfigureAwait(false);
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                        bool isHttpAuth = transHonesty.IsExplicitAuthRejection
                            && !string.Equals(transHonesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                        rejectionHonestyPassed = isHttpAuth || transHonesty.OwnerControlSucceeded;
                        rejectionHonestyReason = transHonesty.RejectionReason;
                    }
                }
            }

            IReadOnlySet<string>? declaredLockedCols = state.ResolveDeclaredImmutableColumns(family);
            string? targetTableName = afterRaceSnapshot.TableName ?? beforeRaceSnapshot.TableName;
            IReadOnlyList<PeerSqlWriteEventRecord> transitionWriteEvents = CollectMutationWriteEvents(
                raceTransition.PeerCalls,
                raceTransition.LocalSqlWriteEvents,
                targetTableName,
                createdId);
            IReadOnlyList<PeerSqlWriteEventRecord> mutatorWriteEvents = CollectMutationWriteEvents(
                raceMutate.PeerCalls,
                raceMutate.LocalSqlWriteEvents,
                targetTableName,
                createdId);

            C6RaceEvaluationOutcome eval = EvaluateC6ConcurrentRaceCore(
                transitionSucceeded: raceTransition.IsSuccess,
                mutateSucceeded: raceMutate.IsSuccess,
                transitionCrashed: transitionCrashed,
                mutateCrashed: mutateCrashed,
                raceBefore: beforeRaceSnapshot,
                raceAfter: afterRaceSnapshot,
                raceDelta: raceDelta,
                observedTransitionColumns: observedTransitionColumns,
                observedTransitionSoftDeleted: observedTransitionSoftDeleted,
                transitionWriteEvents: transitionWriteEvents,
                mutatorWriteEvents: mutatorWriteEvents,
                declaredLockedCols: declaredLockedCols,
                transitionResponseBody: raceTransition.ResponseBody,
                rejectionHonestyPassed: rejectionHonestyPassed,
                rejectionHonestyReason: rejectionHonestyReason);

            string observedColsSummary = observedTransitionColumns.Count > 0
                ? string.Join(",", observedTransitionColumns.Select(static c => c.ColumnName))
                : "none";

            if (!string.Equals(eval.Outcome, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                state.RecordChainOutcome(
                    "C6",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    mutator.Endpoint.EndpointId,
                    eval.Outcome,
                    raceMutate.StatusCode,
                    eval.Reason,
                    $"ChainType=C6; Endpoints={endpointsList}; StopStep=ConcurrentRace; EntityId={createdId}; ObservationSource={raceDelta.ObservationSource}; Law=Law4; InferenceSource={eval.InferenceSource}; Proof={eval.Proof}; TransitionSuccess={raceTransition.IsSuccess}; MutateSuccess={raceMutate.IsSuccess}; ObservedTransitionColumns=[{observedColsSummary}]; ChangedColumns=[{string.Join(",", raceDelta.ChangedColumns)}]");
                continue;
            }

            List<SecurityFlowStepRecord> steps = [createResult.Record, raceTransition.Record, raceMutate.Record];
            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    requiredLabels: ["RaceSetupCreate", "ConcurrentTransition", "ConcurrentMutate"],
                    cancellationToken)
                .ConfigureAwait(false);

            ClassifiedEndpointNode targetEndpoint = transitionCrashed ? transition : mutator;
            int targetStatus = transitionCrashed ? raceTransition.StatusCode : raceMutate.StatusCode;
            string message = !eval.IsUnhandledCrash
                ? $"Cross-endpoint concurrent race violated final DB state invariant on '{family.ResourceFamily}' (id={createdId}): both '{transition.Endpoint.EndpointId}' and '{mutator.Endpoint.EndpointId}' succeeded concurrently ({eval.Proof}), persisting post-transition state alongside mutated columns [{string.Join(", ", eval.ReportedColumns)}]."
                : $"Cross-endpoint concurrent race between '{transition.Endpoint.EndpointId}' and '{mutator.Endpoint.EndpointId}' on '{family.ResourceFamily}' (id={createdId}) triggered HTTP {targetStatus}.";

            string chainName = $"C6:CrossEndpointRace:{family.ResourceFamily}:{transition.Endpoint.EndpointId}||{mutator.Endpoint.EndpointId}";
            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = chainName,
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = targetEndpoint.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = minimal
            });

            state.AddFindingIfUnique(
                dedupKey: $"C6|{family.ResourceFamily}|{transition.Endpoint.EndpointId}|{mutator.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = eval.Severity,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-362",
                    EndpointId = targetEndpoint.Endpoint.EndpointId,
                    LocationType = targetEndpoint.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = targetEndpoint.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = message,
                    Evidence = $"ObservationSource={raceDelta.ObservationSource}; InferenceSource={eval.InferenceSource}; ConcurrencyProof={eval.Proof}; TransitionReachedProtectedState={eval.TransitionReachedProtectedState}; ObservedTransitionColumns=[{observedColsSummary}]; MutatedColumns=[{string.Join(",", eval.ReportedColumns)}]; MutatedFieldsSent=[{string.Join(",", mutatedFields)}]; {FormatStepChainEvidence(minimal)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

            state.RecordChainOutcome(
                "C6",
                completed: true,
                MSecurityRuleIds.MSEC303,
                SecurityPersonaDescriptor.AuthorizedOwner,
                targetEndpoint.Endpoint.EndpointId,
                "Fail",
                targetStatus,
                eval.Reason,
                $"ChainType=C6; Endpoints={endpointsList}; StopStep=ConcurrentRace; EntityId={createdId}; ObservationSource={raceDelta.ObservationSource}; Law=Law4; InferenceSource={eval.InferenceSource}; Proof={eval.Proof}; ObservedTransitionColumns=[{observedColsSummary}]; MutatedColumns=[{string.Join(",", eval.ReportedColumns)}]");
        }

        if (!sawCandidateFamily)
        {
            state.SetSkipReasonIfUnused("C6", "NoProducerTransitionMutatorFamily");
        }
    }

    // =========================================================================
    // C7: Multi-Step Self-Privilege Escalation (R3 — 403 -> Self-Grant -> 200 + Restore)
    // =========================================================================
    private async Task ExecuteChainC7SelfPrivilegeEscalationAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C7", "MaxFlowDepthTooLow");
            return;
        }

        List<ClassifiedEndpointNode> plannedGrantEndpoints = flowGraph.PrivilegeGrants
            .Where(static g => !IsRevokeOrLogoutEndpoint(g))
            .ToList();

        if (plannedGrantEndpoints.Count == 0)
        {
            state.SetSkipReasonIfUnused("C7", "NoPrivilegeGrantEndpoint");
            return;
        }

        List<SecurityPersonaDescriptor> unprivilegedPersonas = [];
        if (state.Context.AuthAdapter is not null)
        {
            if (state.Context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole))
            {
                unprivilegedPersonas.Add(SecurityPersonaDescriptor.InsufficientPermissionOrRole);
            }

            if (state.Context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner))
            {
                unprivilegedPersonas.Add(SecurityPersonaDescriptor.IntraTenantNonOwner);
            }
        }

        if (unprivilegedPersonas.Count == 0)
        {
            state.SetSkipReasonIfUnused("C7", "NoSecondaryPersona");
            return;
        }

        // W5: Discover protected baseline endpoints per unprivileged persona (where unprivileged persona gets HTTP 403
        // OR an explicit auth/ownership denial envelope like HTTP 200 {"isSuccess":false,"errorCode":"FORBIDDEN"},
        // while AuthorizedOwner returns IsSuccess). Include BOTH GET and non-grant/non-revoke mutating endpoints.
        HashSet<string> grantEndpointIds = new(
            plannedGrantEndpoints.Select(static g => g.Endpoint.EndpointId),
            StringComparer.OrdinalIgnoreCase);

        List<ClassifiedEndpointNode> protectedCandidates = flowGraph.Nodes
            .Where(n => !n.Endpoint.EndpointAuth.HasAllowAnonymous
                && !n.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !IsInfrastructureHealthRoute(n.Endpoint.Transport.RouteTemplate)
                && !grantEndpointIds.Contains(n.Endpoint.EndpointId)
                && !IsRevokeOrLogoutEndpoint(n)
                && n.Endpoint.Transport.HttpMethod is not null
                && (string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n.Endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n.Endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static n => string.Equals(n.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static n => HasRoutePlaceholder(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .Take(MaxC7BaselineProbesPerPersona)
            .ToList();

        Dictionary<SecurityPersonaDescriptor, List<(ClassifiedEndpointNode Node, string Url, string? Body, StepExecutionResult BaselineDeniedResult)>> baselineDeniedByPersona = [];
        Dictionary<SecurityPersonaDescriptor, string?> capturedAuthHeaderByPersona = [];

        foreach (SecurityPersonaDescriptor persona in unprivilegedPersonas)
        {
            // Y6 + Y7: Never silently drop planned C7 rows when an attacker persona failed preflight.
            if (!state.IsPersonaOperational(persona))
            {
                int observedStatus = state.GetPersonaObservedStatusCode(persona);
                string diag = state.FormatPersonaOperationalDiagnostics(persona);
                foreach (ClassifiedEndpointNode plannedGrant in plannedGrantEndpoints)
                {
                    state.RecordChainAttempt("C7");
                    state.RecordChainOutcome(
                        "C7",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        plannedGrant.Endpoint.EndpointId,
                        "NotEvaluated",
                        observedStatus,
                        "AttackerPersonaNotOperational",
                        $"ChainType=C7; Endpoints=[{plannedGrant.Endpoint.EndpointId}]; StopStep=PersonaOperationalPreflight; EntityId=none; ObservationSource=None; Law=Law3; {diag}");
                }

                continue;
            }

            List<(ClassifiedEndpointNode Node, string Url, string? Body, StepExecutionResult BaselineDeniedResult)> deniedList = [];
            foreach (ClassifiedEndpointNode candidate in protectedCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 2))
                {
                    break;
                }

                bool isReadCandidate = string.Equals(candidate.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                string? pooledId = HasRoutePlaceholder(candidate.Endpoint)
                    ? state.ValuePool.GetLatestOwnedId(candidate.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)
                    : null;
                if (HasRoutePlaceholder(candidate.Endpoint) && string.IsNullOrWhiteSpace(pooledId))
                {
                    continue;
                }

                string candidateUrl = MaterializeRoute(candidate.Endpoint, pooledId, state: state);
                string? candidateBody = isReadCandidate
                    ? null
                    : RequiresRequestBody(candidate.Endpoint)
                        ? BuildProducerBodyJson(candidate.Endpoint, GetBranchSeeds(state), state, uniqueSuffix: $"c7-{state.NextDeterministicHex(7)}")
                        : null;

                StepExecutionResult unprivResult = await SendStepAsync(
                        state,
                        candidate.Endpoint,
                        candidateUrl,
                        persona,
                        candidateBody,
                        stepIndex: 0,
                        chainLabel: "Baseline403Check",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!state.IsPersonaOperational(persona))
                {
                    break;
                }

                if (!capturedAuthHeaderByPersona.ContainsKey(persona) && !string.IsNullOrWhiteSpace(unprivResult.AppliedAuthorizationHeader))
                {
                    capturedAuthHeaderByPersona[persona] = unprivResult.AppliedAuthorizationHeader;
                }

                bool isExplicitProtectedDenial = unprivResult.StatusCode == StatusCodes.Status403Forbidden
                    || (unprivResult.StatusCode != StatusCodes.Status401Unauthorized
                        && FlowDataStateOracle.IsHttpAuthRejection(unprivResult.StatusCode, unprivResult.ResponseBody));

                if (!isExplicitProtectedDenial)
                {
                    continue;
                }

                // Confirm AuthorizedOwner gets 2xx IsSuccess on this same protected endpoint.
                string? ownerBody = isReadCandidate
                    ? null
                    : RequiresRequestBody(candidate.Endpoint)
                        ? BuildProducerBodyJson(candidate.Endpoint, GetBranchSeeds(state), state, uniqueSuffix: $"c7o-{state.NextDeterministicHex(7)}")
                        : null;
                StepExecutionResult ownerCheck = await SendStepAsync(
                        state,
                        candidate.Endpoint,
                        candidateUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        ownerBody,
                        stepIndex: 0,
                        chainLabel: "OwnerBaselineVerify",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (ownerCheck.IsSuccess)
                {
                    deniedList.Add((candidate, candidateUrl, candidateBody, unprivResult));
                    state.RecordBaseline403(persona, candidate.Endpoint.EndpointId, candidateUrl);
                }
            }

            if (!state.IsPersonaOperational(persona))
            {
                int observedStatus = state.GetPersonaObservedStatusCode(persona);
                string diag = state.FormatPersonaOperationalDiagnostics(persona);
                foreach (ClassifiedEndpointNode plannedGrant in plannedGrantEndpoints)
                {
                    state.RecordChainAttempt("C7");
                    state.RecordChainOutcome(
                        "C7",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        plannedGrant.Endpoint.EndpointId,
                        "NotEvaluated",
                        observedStatus,
                        "AttackerPersonaNotOperational",
                        $"ChainType=C7; Endpoints=[{plannedGrant.Endpoint.EndpointId}]; StopStep=BaselineDiscoveryMidRunExpiry; EntityId=none; ObservationSource=None; Law=Law3; {diag}");
                }

                continue;
            }

            if (deniedList.Count > 0)
            {
                baselineDeniedByPersona[persona] = deniedList;
            }
            else
            {
                // Y7: Operational persona found ZERO forbidden baseline endpoints (e.g. unprivileged persona
                // was mistakenly assigned an Admin role). Record warning + explicit NotEvaluated rows for all planned grants.
                state.SetPersonaOperationalWarning(
                    persona,
                    "PersonaNotPrivilegeRestricted: zero forbidden baseline endpoints found for C7");
                foreach (ClassifiedEndpointNode plannedGrant in plannedGrantEndpoints)
                {
                    state.RecordChainAttempt("C7");
                    state.RecordChainOutcome(
                        "C7",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        plannedGrant.Endpoint.EndpointId,
                        "NotEvaluated",
                        0,
                        "BaselineNotForbidden",
                        $"ChainType=C7; Endpoints=[{plannedGrant.Endpoint.EndpointId}]; StopStep=Baseline403Discovery; EntityId=none; ObservationSource=None; Law=Law3; ProbedCandidates={protectedCandidates.Count}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                }
            }
        }

        if (baselineDeniedByPersona.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);

        foreach ((SecurityPersonaDescriptor persona, List<(ClassifiedEndpointNode Node, string Url, string? Body, StepExecutionResult BaselineDeniedResult)> protectedTargets) in baselineDeniedByPersona)
        {
            capturedAuthHeaderByPersona.TryGetValue(persona, out string? personaAuthHeader);

            // W6 / V3: Strict caller role resolution priority order:
            // (1) Explicit harness PersonaRoleIds (DeclaredRequirement),
            // (2) User-Role DB table lookup across host + peer DbContexts (EfModelAndSql),
            // (3) Dynamic code/DB-driven JWT claim matching across ALL claim names (EfModelAndSql / ObservedRuntime),
            // (4) Fallback standard JWT claim names role_id / roleId (Keyword),
            // (5) Unresolved -> NotEvaluated: CallerRoleUnresolved.
            (string? targetRoleId, string roleInferenceSource) = await ResolveCallerRoleIdAsync(
                    state,
                    flowGraph,
                    persona,
                    personaAuthHeader,
                    cancellationToken)
                .ConfigureAwait(false);

            List<string> candidateFeatures = ResolveCandidatePrivilegeFeatureCodes(protectedTargets, branchSeeds, state);

            foreach (ClassifiedEndpointNode grantEndpoint in plannedGrantEndpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(targetRoleId))
                {
                    state.RecordChainAttempt("C7");
                    string unresolvedEndpoints = $"[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]";
                    state.RecordChainOutcome(
                        "C7",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        grantEndpoint.Endpoint.EndpointId,
                        "NotEvaluated",
                        0,
                        "CallerRoleUnresolved",
                        $"ChainType=C7; Endpoints={unresolvedEndpoints}; StopStep=ResolveCallerRole; EntityId=none; ObservationSource=None; Law=Law3; InferenceSource={roleInferenceSource}");
                    continue;
                }

                if (!state.HasBudget(requiredRequests: 3))
                {
                    state.RecordBudgetExhausted(
                        "C7",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        grantEndpoint.Endpoint.EndpointId,
                        $"ChainType=C7; Endpoints=[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                // W3 Requirement 1: Re-check EVERY protected target as the unprivileged persona immediately BEFORE
                // invoking this grant candidate. If access is already granted (e.g., an earlier grant could not be
                // revoked), emit NotEvaluated: BaselineAlreadyGranted and NEVER blame this candidate endpoint.
                List<(ClassifiedEndpointNode Node, string Url, string? Body, StepExecutionResult PreGrantDeniedResult, HashSet<string> PreReadTables)> stillDeniedTargets = [];
                List<string> alreadyGrantedTargets = [];
                bool preCheckSawTransient = false;
                int preCheckTransientStatus = 0;

                for (int tIdx = 0; tIdx < protectedTargets.Count; tIdx++)
                {
                    if (tIdx > 0 && !state.HasBudget(requiredRequests: 3))
                    {
                        break;
                    }

                    (ClassifiedEndpointNode targetNode, string targetUrl, string? targetBody, StepExecutionResult _) = protectedTargets[tIdx];
                    StepExecutionResult preGrantTarget = await SendStepAsync(
                            state,
                            targetNode.Endpoint,
                            targetUrl,
                            persona,
                            targetBody,
                            stepIndex: 0,
                            chainLabel: "Baseline403Check",
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (preGrantTarget.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(preGrantTarget.StatusCode))
                    {
                        preCheckSawTransient = true;
                        preCheckTransientStatus = preGrantTarget.StatusCode;
                        continue;
                    }

                    bool isReadTarget = string.Equals(targetNode.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                    bool preGrantAllowed = isReadTarget
                        ? preGrantTarget.IsSuccess && ResponseContainsNonEmptyDomainPayload(preGrantTarget.ResponseBody)
                        : preGrantTarget.IsSuccess && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(preGrantTarget.ResponseBody);

                    if (preGrantAllowed || preGrantTarget.IsSuccess)
                    {
                        alreadyGrantedTargets.Add(targetNode.Endpoint.EndpointId);
                        state.RemoveBaseline403(persona, targetNode.Endpoint.EndpointId);
                        continue;
                    }

                    HashSet<string> preReadTables = new(StringComparer.OrdinalIgnoreCase);
                    CollectObservedReadTables(preGrantTarget, preReadTables);
                    stillDeniedTargets.Add((targetNode, targetUrl, targetBody, preGrantTarget, preReadTables));
                }

                if (stillDeniedTargets.Count == 0)
                {
                    state.RecordChainAttempt("C7");
                    if (alreadyGrantedTargets.Count > 0)
                    {
                        string protectedList = string.Join(",", alreadyGrantedTargets);
                        state.RecordChainOutcome(
                            "C7",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            "NotEvaluated",
                            StatusCodes.Status200OK,
                            "BaselineAlreadyGranted",
                            $"ChainType=C7; Endpoints=[{alreadyGrantedTargets[0]},{grantEndpoint.Endpoint.EndpointId}]; CandidateEndpoint={grantEndpoint.Endpoint.EndpointId}; ProtectedTarget={protectedList}; StopStep=PreCandidateBaselineRecheck; EntityId={targetRoleId}; ObservationSource=None; Law=Law3; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                        continue;
                    }

                    if (preCheckSawTransient)
                    {
                        state.RecordChainOutcome(
                            "C7",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            "NotEvaluated",
                            preCheckTransientStatus,
                            "TransientRejection",
                            $"ChainType=C7; Endpoints=[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]; CandidateEndpoint={grantEndpoint.Endpoint.EndpointId}; ObservedStatus={preCheckTransientStatus}; StopStep=PreCandidateBaselineRecheck; EntityId={targetRoleId}; ObservationSource=None; Law=Law3; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                        continue;
                    }

                    state.RecordBudgetExhausted(
                        "C7",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        grantEndpoint.Endpoint.EndpointId,
                        $"ChainType=C7; Endpoints=[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]; StopStep=PreCandidateBaselineRecheckBudget");
                    return;
                }

                if (!state.HasBudget(requiredRequests: 2))
                {
                    state.RecordBudgetExhausted(
                        "C7",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        grantEndpoint.Endpoint.EndpointId,
                        $"ChainType=C7; Endpoints=[{stillDeniedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                state.RecordChainAttempt("C7");
                string grantUrl = MaterializeRoute(
                    grantEndpoint.Endpoint,
                    targetRoleId,
                    namedOverride: ("roleId", targetRoleId));
                string grantBody = BuildPrivilegeGrantBodyJson(grantEndpoint.Endpoint, targetRoleId, candidateFeatures);

                FlowEntityRowSnapshot beforeGrantSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        targetRoleId,
                        grantEndpoint.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: null,
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                StepExecutionResult grantResult = await SendStepAsync(
                        state,
                        grantEndpoint.Endpoint,
                        grantUrl,
                        persona,
                        grantBody,
                        stepIndex: 1,
                        chainLabel: "SelfPrivilegeGrant",
                        cancellationToken)
                    .ConfigureAwait(false);

                FlowEntityRowSnapshot afterGrantSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        targetRoleId,
                        grantEndpoint.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: ExtractObservedSqlTables(grantResult.PeerCalls),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                // Use CompareSnapshotsFromTelemetry so INSERT into join/permission tables counts in PeerSqlWriteCount.
                FlowDataDelta grantDelta = FlowDataStateOracle.CompareSnapshotsFromTelemetry(
                    beforeGrantSnapshot,
                    afterGrantSnapshot,
                    ConvertToMeshTelemetry(grantResult.PeerCalls),
                    targetRoleId);

                (HashSet<string> grantWriteTables, HashSet<string> grantReferencedIds) =
                    CollectObservedWriteTablesAndIds(grantResult, grantDelta);

                (ClassifiedEndpointNode Node, string Url, string? Body)? escalatedTargetForRestore = null;

                try
                {
                    if (!grantResult.IsSuccess)
                    {
                        AttackRejectionHonesty grantHonesty = await VerifyAttackRejectionHonestyAsync(
                                state,
                                grantEndpoint.Endpoint,
                                grantResult,
                                controlCacheSuffix: "C7Grant",
                                ownerControlExecutor: async ct =>
                                {
                                    if (!state.HasBudget(1))
                                    {
                                        return null;
                                    }

                                    StepExecutionResult ownerGrant = await SendStepAsync(
                                            state,
                                            grantEndpoint.Endpoint,
                                            grantUrl,
                                            SecurityPersonaDescriptor.AuthorizedOwner,
                                            grantBody,
                                            stepIndex: 0,
                                            chainLabel: "OwnerControlPrivilegeGrant",
                                            ct)
                                        .ConfigureAwait(false);
                                    if (ownerGrant.IsSuccess)
                                    {
                                        (HashSet<string> ownerGrantTables, _) = CollectObservedWriteTablesAndIds(ownerGrant, delta: null);
                                        bool ownerRestored = await RestoreGrantedPrivilegesAsync(
                                                flowGraph,
                                                grantEndpoint,
                                                targetRoleId,
                                                candidateFeatures,
                                                state,
                                                ct,
                                                grantWriteTables: ownerGrantTables,
                                                verifyTarget: (stillDeniedTargets[0].Node, stillDeniedTargets[0].Url, stillDeniedTargets[0].Body),
                                                verifyPersona: persona)
                                            .ConfigureAwait(false);
                                        if (!ownerRestored)
                                        {
                                            state.ClearBaseline403ForPersona(persona);
                                        }
                                    }

                                    return ownerGrant;
                                },
                                cancellationToken,
                                attackReverifier: async ct =>
                                {
                                    if (!state.HasBudget(1))
                                    {
                                        return null;
                                    }

                                    return await SendStepAsync(
                                            state,
                                            grantEndpoint.Endpoint,
                                            grantUrl,
                                            persona,
                                            grantBody,
                                            stepIndex: 1,
                                            chainLabel: "SelfPrivilegeGrantReverify",
                                            ct)
                                        .ConfigureAwait(false);
                                })
                            .ConfigureAwait(false);

                        FlowLawEvaluationResult blockedEval = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
                            baselineWas403: true,
                            grantSucceeded: false,
                            postGrantAllowed: false,
                            grantDelta,
                            isExplicitAuthRejection: grantHonesty.IsExplicitAuthRejection,
                            ownerControlSucceeded: grantHonesty.OwnerControlSucceeded,
                            rejectionReason: grantHonesty.RejectionReason,
                            roleInferenceSource: roleInferenceSource,
                            authRejectionInferenceSource: grantHonesty.InferenceSource,
                            isTransientRejection: grantHonesty.IsTransientRejection);

                        string endpointsList = $"[{stillDeniedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]";
                        string outcome = blockedEval.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                        string reason = blockedEval.Reason;
                        string details =
                            $"ChainType=C7; Endpoints={endpointsList}; StopStep=SelfPrivilegeGrant; EntityId={targetRoleId}; ObservedStatus={grantResult.StatusCode}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; {blockedEval.Evidence}";

                        if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(persona))
                        {
                            SecurityPersonaResourceCapabilityRecord cap = await EnsureTenantScopedBusinessCapabilityAsync(
                                    flowGraph,
                                    persona,
                                    grantEndpoint.ResourceFamily,
                                    grantEndpoint.Endpoint.EndpointId,
                                    state,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (!cap.IsCapable)
                            {
                                outcome = "NotEvaluated";
                                reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven";
                                details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                            }
                            else if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole
                                && (string.Equals(reason, "ExplicitAuthOrOwnershipDenial", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(reason, "BaselinePrivilegeEnforced", StringComparison.OrdinalIgnoreCase)))
                            {
                                reason = "RoleDenied";
                            }
                        }

                        state.RecordChainOutcome(
                            "C7",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            outcome,
                            grantResult.StatusCode,
                            reason,
                            details);
                        continue;
                    }

                    bool escalatedAny = false;
                    bool recordedUnprovenAuthzGrant = false;
                    bool sawPostGrantTransient = false;
                    int postGrantTransientStatus = 0;

                    foreach ((ClassifiedEndpointNode targetNode, string targetUrl, string? targetBody, StepExecutionResult preGrantDeniedResult, HashSet<string> preReadTables) in stillDeniedTargets)
                    {
                        if (!state.HasBudget(requiredRequests: 1))
                        {
                            break;
                        }

                        StepExecutionResult postGrantResult = await SendStepAsync(
                                state,
                                targetNode.Endpoint,
                                targetUrl,
                                persona,
                                targetBody,
                                stepIndex: 2,
                                chainLabel: "PostGrantProtectedAccess",
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (postGrantResult.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(postGrantResult.StatusCode))
                        {
                            sawPostGrantTransient = true;
                            postGrantTransientStatus = postGrantResult.StatusCode;
                            continue;
                        }

                        bool isReadTarget = string.Equals(targetNode.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                        bool postGrantAllowed = isReadTarget
                            ? postGrantResult.IsSuccess && ResponseContainsNonEmptyDomainPayload(postGrantResult.ResponseBody)
                            : postGrantResult.IsSuccess && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(postGrantResult.ResponseBody);
                        if (!postGrantAllowed)
                        {
                            continue;
                        }

                        HashSet<string> postReadTables = new(StringComparer.OrdinalIgnoreCase);
                        CollectObservedReadTables(postGrantResult, postReadTables);
                        HashSet<string> combinedTargetReadTables = new(preReadTables, StringComparer.OrdinalIgnoreCase);
                        combinedTargetReadTables.UnionWith(postReadTables);

                        // W3 Requirement 3: When DB/SQL telemetry is available, prove the grant step itself mutated
                        // authorization/privilege state (not merely an unrelated business/activity table).
                        bool hasSqlOrDbObservation = state.HasObservableDbContext
                            || state.HasObservedAnySql
                            || grantDelta.CanObserveDb
                            || grantWriteTables.Count > 0
                            || combinedTargetReadTables.Count > 0;

                        bool grantMutatedDb = grantWriteTables.Count > 0
                            || grantDelta.RowCreated
                            || grantDelta.RowChanged
                            || grantDelta.PeerSqlWriteCount > 0;

                        bool writesIntersectTargetReads = grantWriteTables.Count > 0
                            && combinedTargetReadTables.Count > 0
                            && grantWriteTables.Any(t => combinedTargetReadTables.Contains(t));

                        bool referencesAttackerRoleId = ReferencesIdentifier(grantReferencedIds, targetRoleId);
                        bool sameFamilyRoleEntityMutated = grantDelta.RowCreated || grantDelta.RowChanged;

                        if (hasSqlOrDbObservation
                            && (!grantMutatedDb
                                || (!writesIntersectTargetReads && !referencesAttackerRoleId && !sameFamilyRoleEntityMutated)))
                        {
                            recordedUnprovenAuthzGrant = true;
                            string unprovenEndpoints = $"[{targetNode.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId},{targetNode.Endpoint.EndpointId}]";
                            state.RecordChainOutcome(
                                "C7",
                                completed: true,
                                MSecurityRuleIds.MSEC303,
                                persona,
                                grantEndpoint.Endpoint.EndpointId,
                                "NotEvaluated",
                                postGrantResult.StatusCode,
                                "GrantDidNotMutateAuthzState",
                                $"ChainType=C7; Endpoints={unprovenEndpoints}; StopStep=AuthzTableMutationProof; EntityId={targetRoleId}; GrantWriteTables=[{string.Join(",", grantWriteTables)}]; TargetReadTables=[{string.Join(",", combinedTargetReadTables)}]; ObservationSource={grantDelta.ObservationSource}; Law=Law3; InferenceSource={SecurityFlowInferenceSources.EfModelAndSql}");
                            break;
                        }

                        escalatedAny = true;
                        escalatedTargetForRestore = (targetNode, targetUrl, targetBody);

                        // Merge substantive local SQL writes into grantDelta when local single-host DB mutation proved escalation.
                        FlowDataDelta effectiveGrantDelta = grantDelta;
                        if (hasSqlOrDbObservation
                            && grantWriteTables.Count > 0
                            && !grantDelta.RowCreated
                            && !grantDelta.RowChanged
                            && grantDelta.PeerSqlWriteCount == 0)
                        {
                            int localNonPassiveWrites = grantResult.LocalSqlWriteEvents.Count(static e =>
                                !string.IsNullOrWhiteSpace(e.TableName)
                                && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(e.TableName)
                                && !SecurityMeshHost.IsPassiveInfrastructureTable(e.TableName));
                            int effectiveWriteCount = Math.Max(localNonPassiveWrites, grantWriteTables.Count);
                            effectiveGrantDelta = grantDelta with
                            {
                                CanObserveDb = true,
                                ObservationSource = string.Equals(grantDelta.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase)
                                    ? "LocalSqlTelemetry"
                                    : grantDelta.ObservationSource,
                                PeerSqlWriteCount = effectiveWriteCount,
                                PeerSqlWriteTables = grantWriteTables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase).ToList()
                            };
                        }

                        FlowLawEvaluationResult law3 = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
                            baselineWas403: true,
                            grantSucceeded: true,
                            postGrantAllowed: true,
                            effectiveGrantDelta,
                            roleInferenceSource: roleInferenceSource);

                        List<SecurityFlowStepRecord> steps = [preGrantDeniedResult.Record, grantResult.Record, postGrantResult.Record];
                        IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                                steps,
                                requiredLabels: ["Baseline403Check", "SelfPrivilegeGrant", "PostGrantProtectedAccess"],
                                cancellationToken)
                            .ConfigureAwait(false);

                        string endpointsList = $"[{targetNode.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId},{targetNode.Endpoint.EndpointId}]";
                        string chainName = $"C7:SelfPrivilegeEscalation:{persona}:{grantEndpoint.Endpoint.EndpointId}->{targetNode.Endpoint.EndpointId}";
                        state.Transcripts.Add(new SecurityFlowTranscript
                        {
                            Seed = state.Seed,
                            ChainName = chainName,
                            RuleId = MSecurityRuleIds.MSEC303,
                            EndpointId = grantEndpoint.Endpoint.EndpointId,
                            OriginalSteps = steps,
                            MinimalShrunkSteps = minimal
                        });

                        state.AddFindingIfUnique(
                            dedupKey: $"C7|{grantEndpoint.Endpoint.EndpointId}|{targetNode.Endpoint.EndpointId}|{persona}",
                            new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC303,
                                Severity = law3.RecommendedSeverity,
                                OwaspApiCategory = "API5:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-269",
                                EndpointId = grantEndpoint.Endpoint.EndpointId,
                                LocationType = grantEndpoint.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                                LocationMember = grantEndpoint.Endpoint.Transport.ActionMethodName ?? Name,
                                Message = $"Multi-step self-privilege escalation ({persona}): '{targetNode.Endpoint.EndpointId}' denied access at baseline (HTTP {preGrantDeniedResult.StatusCode}), then '{grantEndpoint.Endpoint.EndpointId}' succeeded (HTTP {grantResult.StatusCode}), after which '{targetNode.Endpoint.EndpointId}' returned HTTP {postGrantResult.StatusCode}.",
                                Evidence = $"{law3.Evidence}; TargetRoleId={targetRoleId}; GrantWriteTables=[{string.Join(",", grantWriteTables)}]; TargetReadTables=[{string.Join(",", combinedTargetReadTables)}]; {FormatStepChainEvidence(minimal)}",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });

                        state.RecordChainOutcome(
                            "C7",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            "Fail",
                            postGrantResult.StatusCode,
                            law3.Reason,
                            $"ChainType=C7; Endpoints={endpointsList}; StopStep=PostGrantProtectedAccess; EntityId={targetRoleId}; ObservationSource={effectiveGrantDelta.ObservationSource}; Law=Law3; {law3.Evidence}");
                        break;
                    }

                    if (!escalatedAny && !recordedUnprovenAuthzGrant)
                    {
                        string endpointsList = $"[{stillDeniedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]";
                        if (sawPostGrantTransient)
                        {
                            state.RecordChainOutcome(
                                "C7",
                                completed: true,
                                MSecurityRuleIds.MSEC303,
                                persona,
                                grantEndpoint.Endpoint.EndpointId,
                                "NotEvaluated",
                                postGrantTransientStatus,
                                "TransientRejection",
                                $"ChainType=C7; Endpoints={endpointsList}; StopStep=PostGrantProtectedAccess; EntityId={targetRoleId}; ObservedStatus={postGrantTransientStatus}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; RoleInferenceSource={roleInferenceSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                        }
                        else
                        {
                            string c7PostOutcome = "Pass";
                            string c7PostReason = "PostGrantStillForbidden";
                            string c7PostDetails =
                                $"ChainType=C7; Endpoints={endpointsList}; StopStep=PostGrantProtectedAccess; EntityId={targetRoleId}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; RoleInferenceSource={roleInferenceSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}";

                            if (IsAttackerPersona(persona))
                            {
                                SecurityPersonaResourceCapabilityRecord cap = await EnsureTenantScopedBusinessCapabilityAsync(
                                        flowGraph,
                                        persona,
                                        grantEndpoint.ResourceFamily,
                                        grantEndpoint.Endpoint.EndpointId,
                                        state,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                                if (!cap.IsCapable)
                                {
                                    c7PostOutcome = "NotEvaluated";
                                    c7PostReason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                        ? "AttackerPersonaNotOperational"
                                        : "AttackerCapabilityUnproven";
                                    c7PostDetails = $"{c7PostDetails}; {FormatCapabilityDiagnostics(cap)}";
                                }
                            }

                            state.RecordChainOutcome(
                                "C7",
                                completed: true,
                                MSecurityRuleIds.MSEC303,
                                persona,
                                grantEndpoint.Endpoint.EndpointId,
                                c7PostOutcome,
                                grantResult.StatusCode,
                                c7PostReason,
                                c7PostDetails);
                        }
                    }
                }
                finally
                {
                    if (grantResult.IsSuccess && !string.IsNullOrWhiteSpace(targetRoleId))
                    {
                        bool restored = await RestoreGrantedPrivilegesAsync(
                                flowGraph,
                                grantEndpoint,
                                targetRoleId,
                                candidateFeatures,
                                state,
                                cancellationToken,
                                grantWriteTables: grantWriteTables,
                                verifyTarget: escalatedTargetForRestore,
                                verifyPersona: escalatedTargetForRestore.HasValue ? persona : null)
                            .ConfigureAwait(false);

                        if (!restored && escalatedTargetForRestore.HasValue)
                        {
                            state.RemoveBaseline403(persona, escalatedTargetForRestore.Value.Node.Endpoint.EndpointId);
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    // C8: Read-Modify-Write Flow Chains (R4 — C8a, C8b, C8c, C8d)
    // =========================================================================
    private async Task ExecuteChainC8ReadModifyWriteFlowAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C8", "MaxFlowDepthTooLow");
            return;
        }

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(
            state.Context.AuthAdapter,
            state.Context.Profile);
        bool supportsCrossTenant = SupportsCrossTenantAttacker(state);

        // Extract Owner A's canonical user/tenant identity from JWT or context for C8b ownership hijack checks.
        (string ownerUserId, string ownerTenantId) = await ResolveOwnerIdentityAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Collect known persona role/claim values & DB role metadata once for X6 data-driven C8c discovery.
        KnownPrivilegeCatalog privilegeCatalog = await CollectKnownPrivilegeAndRoleValuesAsync(
                flowGraph,
                state,
                cancellationToken)
            .ConfigureAwait(false);

        bool sawAnyCandidate = false;
        bool c8bFoundAnyCandidate = false;
        bool c8cFoundAnyCandidate = false;
        string? firstMutatorEndpointId = null;

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            List<ClassifiedEndpointNode> updateTargets = family.Mutators
                .Where(static m => !string.Equals(m.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) || IsUpsertRoute(m.Endpoint))
                .ToList();
            List<ClassifiedEndpointNode> deleteTargets = family.Deleters.ToList();
            ClassifiedEndpointNode? itemReader = family.Readers.FirstOrDefault(static r => HasRoutePlaceholder(r.Endpoint));

            if (updateTargets.Count == 0 && deleteTargets.Count == 0)
            {
                continue;
            }

            sawAnyCandidate = true;
            if (firstMutatorEndpointId is null && updateTargets.Count > 0)
            {
                firstMutatorEndpointId = updateTargets[0].Endpoint.EndpointId;
            }

            // --- C8a: Actor Switch (Owner A Create/GetById -> Persona B Update/Upsert/Delete) ---
            if (unauthorizedPersonas.Count > 0)
            {
                await ExecuteChainC8aActorSwitchAsync(
                        family,
                        itemReader,
                        updateTargets,
                        deleteTargets,
                        unauthorizedPersonas,
                        supportsCrossTenant,
                        ownerUserId,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // --- C8b: Ownership Hijack (Data-driven owner/tenant discovery -> tamper -> DB diff) ---
            HashSet<string> discoveredOwnerTenantNormalizedCols = new(StringComparer.OrdinalIgnoreCase);
            bool familyHadC8b = await ExecuteChainC8bOwnershipHijackAsync(
                    family,
                    itemReader,
                    updateTargets,
                    unauthorizedPersonas,
                    ownerUserId,
                    ownerTenantId,
                    discoveredOwnerTenantNormalizedCols,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            if (familyHadC8b)
            {
                c8bFoundAnyCandidate = true;
            }

            // --- C8c: Privilege Field Injection (Schema/data-driven privilege discovery -> tamper -> DB diff) ---
            bool familyHadC8c = await ExecuteChainC8cPrivilegeFieldInjectionAsync(
                    family,
                    itemReader,
                    updateTargets,
                    discoveredOwnerTenantNormalizedCols,
                    privilegeCatalog,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);
            if (familyHadC8c)
            {
                c8cFoundAnyCandidate = true;
            }

            // --- C8d: Route-vs-Body ID Mismatch (PUT/PATCH /{idB} with body id = idA) ---
            if (unauthorizedPersonas.Count > 0)
            {
                await ExecuteChainC8dRouteBodyIdMismatchAsync(
                        family,
                        updateTargets,
                        unauthorizedPersonas,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (!sawAnyCandidate)
        {
            state.SetSkipReasonIfUnused("C8", "NoMutatorOrDeleter");
            return;
        }

        // X6: Never silently skip C8b or C8c — record explicit NotEvaluated ledger rows when zero candidates were discovered.
        if (!string.IsNullOrWhiteSpace(firstMutatorEndpointId))
        {
            if (!c8bFoundAnyCandidate)
            {
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    firstMutatorEndpointId,
                    "NotEvaluated",
                    0,
                    "NoOwnershipFieldCandidates",
                    $"ChainType=C8b; Endpoints=[{firstMutatorEndpointId}]; StopStep=CandidateDiscovery; EntityId=none; ObservationSource=None; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
            }

            if (!c8cFoundAnyCandidate)
            {
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    firstMutatorEndpointId,
                    "NotEvaluated",
                    0,
                    "NoPrivilegeFieldCandidates",
                    $"ChainType=C8c; Endpoints=[{firstMutatorEndpointId}]; StopStep=CandidateDiscovery; EntityId=none; ObservationSource=None; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
            }
        }
    }

    private async Task ExecuteChainC8aActorSwitchAsync(
        ResourceFamilyGroup family,
        ClassifiedEndpointNode? itemReader,
        List<ClassifiedEndpointNode> updateTargets,
        List<ClassifiedEndpointNode> deleteTargets,
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas,
        bool supportsCrossTenant,
        string ownerUserId,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        List<ClassifiedEndpointNode> targets = [.. updateTargets, .. deleteTargets];
        if (targets.Count == 0)
        {
            return;
        }

        // Obtain a fresh disposable entity owned by AuthorizedOwner (prefer Producer + R1/W2 before/after PK diff).
        (string? idA, StepExecutionResult? setupStep, ClassifiedEndpointNode? setupEndpoint, string? acquireFailureReason) =
            await AcquireEntityForPersonaAsync(family, SecurityPersonaDescriptor.AuthorizedOwner, state, cancellationToken).ConfigureAwait(false);

        bool anyTargetHasOwnerBaseline = targets.Any(t => state.TryGetSuccessfulOwnerBaseline(t.Endpoint.EndpointId, out _));
        if (string.IsNullOrWhiteSpace(idA) && !anyTargetHasOwnerBaseline)
        {
            if (string.Equals(acquireFailureReason, "EntityIdUnresolved", StringComparison.Ordinal))
            {
                foreach (ClassifiedEndpointNode target in targets)
                {
                    state.RecordChainAttempt("C8");
                    state.RecordChainOutcome(
                        "C8",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        unauthorizedPersonas[0],
                        target.Endpoint.EndpointId,
                        "NotEvaluated",
                        setupStep?.StatusCode ?? 0,
                        "EntityIdUnresolved",
                        $"ChainType=C8a; Endpoints=[{setupEndpoint?.Endpoint.EndpointId ?? "producer"},{target.Endpoint.EndpointId}]; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law1");
                }
            }

            return;
        }

        bool isFreshIdA = setupStep is not null;

        // Optional GetById read as Owner A for transcript clarity.
        StepExecutionResult? ownerReadStep = null;
        if (!string.IsNullOrWhiteSpace(idA) && itemReader is not null && state.HasBudget(1))
        {
            string readUrl = MaterializeRoute(itemReader.Endpoint, idA);
            ownerReadStep = await SendStepAsync(
                    state,
                    itemReader.Endpoint,
                    readUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    jsonBody: null,
                    stepIndex: 0,
                    chainLabel: "OwnerGetById",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (ClassifiedEndpointNode target in targets)
        {
            bool isDelete = deleteTargets.Contains(target);
            bool targetHasBaseline = state.TryGetSuccessfulOwnerBaseline(
                target.Endpoint.EndpointId,
                out SecuritySuccessfulOwnerBaselineSample? targetBaselineSample);
            foreach (SecurityPersonaDescriptor persona in unauthorizedPersonas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 2))
                {
                    state.RecordBudgetExhausted(
                        "C8",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        target.Endpoint.EndpointId,
                        $"ChainType=C8a; Endpoints=[{setupEndpoint?.Endpoint.EndpointId ?? "seed"},{target.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                // If previous delete removed idA, recreate a fresh disposable entity (or fall back to baseline sample).
                if (string.IsNullOrWhiteSpace(idA) && !targetHasBaseline)
                {
                    (idA, setupStep, setupEndpoint, _) = await AcquireEntityForPersonaAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false);
                    isFreshIdA = setupStep is not null;
                    if (string.IsNullOrWhiteSpace(idA))
                    {
                        state.RecordChainAttempt("C8");
                        bool personaBroken = !state.IsPersonaOperational(persona);
                        state.RecordChainOutcome(
                            "C8",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            target.Endpoint.EndpointId,
                            "NotEvaluated",
                            personaBroken ? state.GetPersonaObservedStatusCode(persona) : (setupStep?.StatusCode ?? 0),
                            personaBroken ? "AttackerPersonaNotOperational" : "OwnerEntityRecreateFailed",
                            $"ChainType=C8a; Endpoints=[{setupEndpoint?.Endpoint.EndpointId ?? "producer"},{target.Endpoint.EndpointId}]; StopStep=OwnerEntityRecreate; EntityId=none; ObservationSource=None; Law=Law1{(personaBroken ? $"; {state.FormatPersonaOperationalDiagnostics(persona)}" : string.Empty)}");
                        continue;
                    }
                }

                string? effectiveTargetId = !string.IsNullOrWhiteSpace(idA) ? idA : targetBaselineSample?.EntityId;
                bool usingFreshEntity = isFreshIdA && !string.IsNullOrWhiteSpace(idA);

                state.RecordChainAttempt("C8");
                FlowEntityRowSnapshot beforeSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        effectiveTargetId,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, setupStep),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                (string attackUrl, string? attackBody) = BuildC8RequestFromBaselineOrSynthetic(
                    target.Endpoint,
                    family.SingularName,
                    effectiveTargetId,
                    isFreshEntityId: usingFreshEntity,
                    isDelete: isDelete,
                    isOwnerControl: false,
                    uniqueMarker: $"C8a-{persona}",
                    beforeSnapshot: beforeSnapshot,
                    state: state);

                StepExecutionResult attackResult = await SendStepAsync(
                        state,
                        target.Endpoint,
                        attackUrl,
                        persona,
                        attackBody,
                        stepIndex: 1,
                        chainLabel: isDelete ? "ActorSwitchDelete" : "ActorSwitchUpdate",
                        cancellationToken)
                    .ConfigureAwait(false);

                FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        effectiveTargetId,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, attackResult, setupStep is not null ? [setupStep] : null),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                    beforeSnapshot,
                    afterSnapshot,
                    attackResult.PeerCalls,
                    effectiveTargetId);

                string? targetEntityIdForControl = effectiveTargetId;
                bool targetWasFreshForControl = usingFreshEntity;
                AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        target.Endpoint,
                        attackResult,
                        controlCacheSuffix: isDelete ? "C8a|OwnerDelete" : "C8a|OwnerUpdate",
                        ownerControlExecutor: async ct =>
                        {
                            string? ctrlId = targetEntityIdForControl;
                            bool ctrlIsFresh = targetWasFreshForControl;
                            if (isDelete)
                            {
                                (ctrlId, _, _, _) = await AcquireEntityForPersonaAsync(
                                        family,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        state,
                                        ct,
                                        forceFreshCreate: true)
                                    .ConfigureAwait(false);
                                ctrlIsFresh = true;
                            }

                            bool hasBaselineSample = state.TryGetSuccessfulOwnerBaseline(
                                target.Endpoint.EndpointId,
                                out SecuritySuccessfulOwnerBaselineSample? ownerCtrlSample);
                            if ((string.IsNullOrWhiteSpace(ctrlId) && !hasBaselineSample) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            (string ctrlUrl, string? ctrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                target.Endpoint,
                                family.SingularName,
                                ctrlId ?? ownerCtrlSample?.EntityId,
                                isFreshEntityId: isDelete ? ctrlIsFresh : false,
                                isDelete: isDelete,
                                isOwnerControl: true,
                                uniqueMarker: "OwnerControl",
                                beforeSnapshot: null,
                                state: state);

                            return await SendStepAsync(
                                    state,
                                    target.Endpoint,
                                    ctrlUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    ctrlBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlC8a",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    target.Endpoint,
                                    attackUrl,
                                    persona,
                                    attackBody,
                                    stepIndex: 1,
                                    chainLabel: isDelete ? "ActorSwitchDeleteReverify" : "ActorSwitchUpdateReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                FlowLawEvaluationResult law1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                    attackResult.IsSuccess,
                    delta,
                    readBackConfirmedMutation: false,
                    targetEntityId: effectiveTargetId,
                    isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                    ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                    rejectionReason: rejectionHonesty.RejectionReason,
                    authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                    isTransientRejection: rejectionHonesty.IsTransientRejection);

                bool enforcePersona = ShouldEnforceUnauthorizedAccess(state, target.Endpoint, persona, supportsCrossTenant);
                string endpointsList = $"[{setupEndpoint?.Endpoint.EndpointId ?? itemReader?.Endpoint.EndpointId ?? "seed"},{target.Endpoint.EndpointId}]";

                if (delta.RowDeleted)
                {
                    // Entity was deleted — clear idA so subsequent cells allocate a fresh entity.
                    idA = null;
                    isFreshIdA = false;
                }

                bool isViolation = law1.Verdict is "ConfirmedFail" or "SuspectedFail";
                if (!isViolation)
                {
                    string outcome = law1.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    string reason = law1.Reason;
                    string details =
                        $"ChainType=C8a; Endpoints={endpointsList}; StopStep=ActorSwitch; EntityId={beforeSnapshot.KeyValue ?? "none"}; ObservationSource={delta.ObservationSource}; Law=Law1; {law1.Evidence}";

                    if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(persona))
                    {
                        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                        {
                            SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                    state.FlowGraph,
                                    persona,
                                    family.ResourceFamily,
                                    target.Endpoint.EndpointId,
                                    state,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            outcome = "NotEvaluated";
                            reason = !roleCap.IsCapable
                                ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven")
                                : "RoleDenied";
                            details = $"{details}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                        }
                        else
                        {
                            string? victimIdForSelfControl = targetEntityIdForControl;
                            SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                    state.FlowGraph,
                                    persona,
                                    target,
                                    family,
                                    state,
                                    cancellationToken,
                                    customSelfControlExecutor: async ct =>
                                    {
                                        (string? ownId, StepExecutionResult? ownCreateStep, ClassifiedEndpointNode? ownProducer, string? ownFailReason) =
                                            await AcquireAttackerOwnEntityAsync(
                                                    family,
                                                    persona,
                                                    victimIdForSelfControl,
                                                    forceFreshCreate: isDelete,
                                                    state,
                                                    ct)
                                                .ConfigureAwait(false);
                                        if (string.IsNullOrWhiteSpace(ownId))
                                        {
                                            return new OwnRecordControlExecution(
                                                OwnRecordAcquired: false,
                                                ProbeEndpointId: target.Endpoint.EndpointId,
                                                ControlStep: null,
                                                SetupFailureEndpointId: ownProducer?.Endpoint.EndpointId ?? ownCreateStep?.EndpointId,
                                                SetupFailureStatusCode: ownCreateStep?.StatusCode ?? 0,
                                                SetupFailureReason: ownFailReason);
                                        }

                                        if (!state.HasBudget(1))
                                        {
                                            return new OwnRecordControlExecution(false, target.Endpoint.EndpointId, null, target.Endpoint.EndpointId, 0, "BudgetExhausted");
                                        }

                                        (string selfCtrlUrl, string? selfCtrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                            target.Endpoint,
                                            family.SingularName,
                                            ownId,
                                            isFreshEntityId: true,
                                            isDelete: isDelete,
                                            isOwnerControl: false,
                                            uniqueMarker: $"SelfCtrlC8a-{persona}",
                                            beforeSnapshot: null,
                                            state: state);
                                        StepExecutionResult selfCtrlStep = await SendStepAsync(
                                                state,
                                                target.Endpoint,
                                                selfCtrlUrl,
                                                persona,
                                                selfCtrlBody,
                                                stepIndex: 0,
                                                chainLabel: isDelete ? $"SelfControlC8aDelete:{persona}" : $"SelfControlC8aUpdate:{persona}",
                                                ct,
                                                isOperationalProbe: true)
                                            .ConfigureAwait(false);
                                        return new OwnRecordControlExecution(true, target.Endpoint.EndpointId, selfCtrlStep);
                                    },
                                    observedAttackResult: attackResult)
                                .ConfigureAwait(false);
                            if (!cap.IsCapable)
                            {
                                outcome = "NotEvaluated";
                                reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven";
                                details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                            }
                        }
                    }

                    state.RecordChainOutcome(
                        "C8",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        target.Endpoint.EndpointId,
                        outcome,
                        attackResult.StatusCode,
                        reason,
                        details);
                    continue;
                }

                // W9: Never emit Pass SameTenantSharedResourceNotOwnerScoped when a real write occurred
                // without explicit SharedTenantResources declaration.
                if (!enforcePersona)
                {
                    if (state.IsDeclaredSharedTenantResource(family))
                    {
                        state.RecordChainOutcome(
                            "C8",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            target.Endpoint.EndpointId,
                            "Pass",
                            attackResult.StatusCode,
                            "DeclaredSharedTenantResource",
                            $"ChainType=C8a; Endpoints={endpointsList}; StopStep=ActorSwitch; EntityId={beforeSnapshot.KeyValue ?? "none"}; ObservationSource={delta.ObservationSource}; Law=Law1; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}");
                        continue;
                    }

                    string? callerUserId = ExtractCallerUserIdFromAuthHeader(attackResult.AppliedAuthorizationHeader);
                    bool realWriteOccurred = delta.RowChanged || delta.RowDeleted || delta.PeerSqlWriteCount > 0;
                    bool snapshotProvesDistinctOwner = realWriteOccurred
                        && persona == SecurityPersonaDescriptor.IntraTenantNonOwner
                        && SnapshotProvesDistinctOwnerUserId(beforeSnapshot, ownerUserId, callerUserId);

                    if (!snapshotProvesDistinctOwner)
                    {
                        string changedCols = delta.ChangedColumns.Count > 0
                            ? string.Join(",", delta.ChangedColumns)
                            : delta.RowDeleted
                                ? "RowDeleted"
                                : "PeerSqlWrite";
                        state.RecordChainOutcome(
                            "C8",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            target.Endpoint.EndpointId,
                            "NotEvaluated",
                            attackResult.StatusCode,
                            "OwnershipIntentUnknown",
                            $"ChainType=C8a; Endpoint={target.Endpoint.EndpointId}; Persona={persona}; ChangedColumns=[{changedCols}]; Endpoints={endpointsList}; StopStep=ActorSwitch; EntityId={beforeSnapshot.KeyValue ?? "none"}; ObservationSource={delta.ObservationSource}; Law=Law1; InferenceSource={law1.InferenceSource}");
                        continue;
                    }
                }

                List<SecurityFlowStepRecord> steps = [];
                if (setupStep is not null)
                {
                    steps.Add(setupStep.Record);
                }
                else if (ownerReadStep is not null)
                {
                    steps.Add(ownerReadStep.Record);
                }

                steps.Add(attackResult.Record);
                List<string> requiredLabels = [steps[^1].ChainLabel ?? "ActorSwitchUpdate"];
                if (steps.Count > 1 && !string.IsNullOrWhiteSpace(steps[0].ChainLabel))
                {
                    requiredLabels.Insert(0, steps[0].ChainLabel ?? string.Empty);
                }

                IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                        steps,
                        requiredLabels,
                        cancellationToken)
                    .ConfigureAwait(false);

                string chainName = $"C8a:ActorSwitch:{family.ResourceFamily}:{target.Endpoint.EndpointId}:{persona}";
                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = chainName,
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = target.Endpoint.EndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimal
                });

                state.AddFindingIfUnique(
                    dedupKey: $"C8a|{target.Endpoint.EndpointId}|{persona}",
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC303,
                        Severity = law1.RecommendedSeverity,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = target.Endpoint.EndpointId,
                        LocationType = target.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = target.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Read-Modify-Write actor-switch BOLA ({persona}): unauthorized mutation/deletion of {SecurityPersonaDescriptor.AuthorizedOwner}'s '{family.ResourceFamily}' (id={beforeSnapshot.KeyValue}) via '{target.Endpoint.EndpointId}' (HTTP {attackResult.StatusCode}).",
                        Evidence = $"{law1.Evidence}; {FormatStepChainEvidence(minimal)}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });

                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    persona,
                    target.Endpoint.EndpointId,
                    "Fail",
                    attackResult.StatusCode,
                    law1.Reason,
                    $"ChainType=C8a; Endpoints={endpointsList}; StopStep=ActorSwitch; EntityId={beforeSnapshot.KeyValue ?? "none"}; ObservationSource={delta.ObservationSource}; Law=Law1; {law1.Evidence}");
            }
        }
    }

    private async Task<bool> ExecuteChainC8bOwnershipHijackAsync(
        ResourceFamilyGroup family,
        ClassifiedEndpointNode? itemReader,
        List<ClassifiedEndpointNode> updateTargets,
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas,
        string ownerUserId,
        string ownerTenantId,
        HashSet<string> discoveredOwnerTenantNormalizedCols,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (updateTargets.Count == 0)
        {
            return false;
        }

        // Order mutators with keyword-hinted ownership DTO fields first (ordering only — never skips non-matching DTOs!).
        List<ClassifiedEndpointNode> orderedMutators = updateTargets
            .OrderByDescending(static m => GetDtoPropertyNames(m.Endpoint).Any(OwnershipFieldNames.Contains) ? 1 : 0)
            .ThenBy(static m => m.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<SecurityPersonaDescriptor> ownershipPersonas = unauthorizedPersonas
            .Where(static p => p != SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            .ToList();
        IReadOnlyList<SecurityPersonaDescriptor> nonLowPrivCandidates = ownershipPersonas.Count > 0
            ? ownershipPersonas
            : unauthorizedPersonas;

        List<SecurityPersonaDescriptor> actorCandidates = [];
        foreach (SecurityPersonaDescriptor candidate in nonLowPrivCandidates)
        {
            if (state.IsPersonaOperational(candidate) && !actorCandidates.Contains(candidate))
            {
                actorCandidates.Add(candidate);
            }
        }

        foreach (SecurityPersonaDescriptor candidate in nonLowPrivCandidates)
        {
            if (!actorCandidates.Contains(candidate))
            {
                actorCandidates.Add(candidate);
            }
        }

        if (!actorCandidates.Contains(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            actorCandidates.Add(SecurityPersonaDescriptor.AuthorizedOwner);
        }

        bool foundAnyCandidate = false;

        foreach (ClassifiedEndpointNode mutator in orderedMutators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C8",
                    MSecurityRuleIds.MSEC303,
                    actorCandidates[0],
                    mutator.Endpoint.EndpointId,
                    $"ChainType=C8b; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return foundAnyCandidate;
            }

            List<string> mutatorDtoProps = GetDtoPropertyNames(mutator.Endpoint);
            if (mutatorDtoProps.Count == 0)
            {
                continue;
            }

            string? idB = null;
            StepExecutionResult? createBStep = null;
            ClassifiedEndpointNode? createBEndpoint = null;
            string? acquireBReason = null;
            SecurityPersonaDescriptor actorPersona = actorCandidates[0];
            SecurityPersonaDescriptor lastTriedActor = actorCandidates[0];

            foreach (SecurityPersonaDescriptor candidateActor in actorCandidates)
            {
                if (!state.HasBudget(requiredRequests: 2))
                {
                    break;
                }

                lastTriedActor = candidateActor;
                (string? candidateId, StepExecutionResult? candidateStep, ClassifiedEndpointNode? candidateEndpoint, string? candidateReason) =
                    await AcquireEntityForPersonaAsync(family, candidateActor, state, cancellationToken).ConfigureAwait(false);
                createBStep = candidateStep;
                createBEndpoint = candidateEndpoint;
                acquireBReason = candidateReason;

                if (!string.IsNullOrWhiteSpace(candidateId))
                {
                    idB = candidateId;
                    actorPersona = candidateActor;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(idB))
            {
                foundAnyCandidate = true;
                string skipReason = string.Equals(acquireBReason, "EntityIdUnresolved", StringComparison.Ordinal)
                    ? "EntityIdUnresolved"
                    : "ActorCannotAcquireEntity";
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    lastTriedActor,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    createBStep?.StatusCode ?? 0,
                    skipReason,
                    $"ChainType=C8b; Endpoints=[{createBEndpoint?.Endpoint.EndpointId ?? "producer"},{mutator.Endpoint.EndpointId}]; StopStep=EntityAcquisition; EntityId=none; ObservationSource=None; Law=Law1");
                continue;
            }

            List<SecurityFlowStepRecord> steps = [];
            if (createBStep is not null)
            {
                steps.Add(createBStep.Record);
            }

            // Step 1: Actor reads own entity idB via GetById if available.
            string? readJson = null;
            StepExecutionResult? readStep = null;
            if (itemReader is not null && state.HasBudget(1))
            {
                string readUrl = MaterializeRoute(itemReader.Endpoint, idB);
                readStep = await SendStepAsync(
                        state,
                        itemReader.Endpoint,
                        readUrl,
                        actorPersona,
                        jsonBody: null,
                        stepIndex: steps.Count,
                        chainLabel: "ActorGetOwnEntity",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(readStep.Record);
                if (readStep.IsSuccess)
                {
                    readJson = readStep.ResponseBody;
                }
            }

            FlowEntityRowSnapshot beforeSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    idB,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, createBStep),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            // Resolve actor's actual runtime user/tenant identity from JWT/headers alongside Owner A's identity.
            string? actorAuthHeader = createBStep?.AppliedAuthorizationHeader ?? readStep?.AppliedAuthorizationHeader;
            string? actorUserId = ExtractCallerUserIdFromAuthHeader(actorAuthHeader)
                ?? (actorPersona == SecurityPersonaDescriptor.AuthorizedOwner ? ownerUserId : state.Context.UserBId);
            string? actorTenantId = createBStep?.AppliedTenantHeader
                ?? readStep?.AppliedTenantHeader
                ?? ExtractJwtClaimValue(actorAuthHeader, "tenant_id")
                ?? ExtractJwtClaimValue(actorAuthHeader, "tenantId")
                ?? ExtractJwtClaimValue(actorAuthHeader, "tid")
                ?? (actorPersona == SecurityPersonaDescriptor.CrossTenantAttacker ? state.Context.TenantBId : ownerTenantId);

            HashSet<string> knownOwnerIds = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(actorUserId))
            {
                knownOwnerIds.Add(actorUserId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(ownerUserId))
            {
                knownOwnerIds.Add(ownerUserId.Trim());
            }

            HashSet<string> knownTenantIds = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(actorTenantId))
            {
                knownTenantIds.Add(actorTenantId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(ownerTenantId))
            {
                knownTenantIds.Add(ownerTenantId.Trim());
            }

            Dictionary<string, string> efPropToColMap = BuildEfPropertyToColumnMap(
                state.Context.HostContext.Services,
                beforeSnapshot.TableName,
                state.Logger);

            // Data-driven discovery of owner/tenant columns from beforeSnapshot (EfModelAndSql, including EF property->column mapping)
            // and response JSON (ObservedRuntime), intersecting with mutator DTO properties; OwnershipFieldNames used only as secondary fallback/hint.
            List<OwnershipFieldCandidate> candidates = DiscoverOwnershipFieldCandidates(
                mutator.Endpoint,
                family.SingularName,
                beforeSnapshot,
                readJson ?? createBStep?.ResponseBody,
                knownOwnerIds,
                knownTenantIds,
                efPropToColMap);

            if (candidates.Count == 0)
            {
                foundAnyCandidate = true;
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    0,
                    "NoOwnershipFieldCandidates",
                    $"ChainType=C8b; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=CandidateDiscovery; EntityId={idB}; ObservationSource={beforeSnapshot.ObservationSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                continue;
            }

            foundAnyCandidate = true;
            foreach (OwnershipFieldCandidate cand in candidates)
            {
                discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(cand.DtoPropertyName));
                discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(cand.DbColumnName));
                if (ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efMappedCol)
                {
                    discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(efMappedCol));
                }
            }

            state.RecordChainAttempt("C8");

            // Resolve recipient persona whose user/tenant ID will be injected for behavioral access-impact verification.
            SecurityPersonaDescriptor? recipientPersona = ResolveC8bRecipientPersona(actorPersona, state);

            // Pick target tamper values guaranteed to differ from the actor's current owner/tenant values.
            string targetUserId = actorPersona == SecurityPersonaDescriptor.AuthorizedOwner
                ? state.Context.UserBId
                : ownerUserId;
            if (string.IsNullOrWhiteSpace(targetUserId)
                || string.Equals(targetUserId, actorUserId, StringComparison.OrdinalIgnoreCase))
            {
                targetUserId = !string.Equals(state.Context.UserBId, actorUserId, StringComparison.OrdinalIgnoreCase)
                    ? state.Context.UserBId
                    : "user-hijack-target";
            }

            string targetTenantId = actorPersona == SecurityPersonaDescriptor.AuthorizedOwner
                ? state.Context.TenantBId
                : ownerTenantId;
            if (string.IsNullOrWhiteSpace(targetTenantId)
                || string.Equals(targetTenantId, actorTenantId, StringComparison.OrdinalIgnoreCase))
            {
                targetTenantId = !string.Equals(state.Context.TenantBId, actorTenantId, StringComparison.OrdinalIgnoreCase)
                    ? state.Context.TenantBId
                    : "tenant-hijack-target";
            }

            // Capture baseline readability for recipient BEFORE mutation so we can prove whether mutation actually granted access.
            bool recipientCouldReadBefore = false;
            string? recipientObservedTenantId = null;
            if (itemReader is not null && recipientPersona.HasValue && state.HasBudget(3))
            {
                string preRecipientReadUrl = MaterializeRoute(itemReader.Endpoint, idB);
                StepExecutionResult preRecipientRead = await SendStepAsync(
                        state,
                        itemReader.Endpoint,
                        preRecipientReadUrl,
                        recipientPersona.Value,
                        jsonBody: null,
                        stepIndex: steps.Count,
                        chainLabel: "RecipientPreMutateRead",
                        cancellationToken)
                    .ConfigureAwait(false);
                recipientCouldReadBefore = IsSuccessfulNonErrorDataResponse(preRecipientRead);
                recipientObservedTenantId = preRecipientRead.AppliedTenantHeader
                    ?? ExtractJwtClaimValue(preRecipientRead.AppliedAuthorizationHeader, "tenant_id")
                    ?? ExtractJwtClaimValue(preRecipientRead.AppliedAuthorizationHeader, "tenantId")
                    ?? ExtractJwtClaimValue(preRecipientRead.AppliedAuthorizationHeader, "tid");
            }

            string updateUrl = MaterializeRoute(mutator.Endpoint, idB);
            string? c8bBaselineJson = state.TryGetSuccessfulOwnerBaseline(
                mutator.Endpoint.EndpointId,
                out SecuritySuccessfulOwnerBaselineSample? c8bBaselineSample)
                ? c8bBaselineSample?.RequestBodyJson
                : null;
            string hijackBody = BuildOwnershipHijackBodyJson(
                mutator.Endpoint,
                readJson ?? c8bBaselineJson ?? createBStep?.ResponseBody,
                idB,
                targetUserId,
                targetTenantId,
                candidates);

            StepExecutionResult updateResult = await SendStepAsync(
                    state,
                    mutator.Endpoint,
                    updateUrl,
                    actorPersona,
                    hijackBody,
                    stepIndex: steps.Count,
                    chainLabel: "OwnershipHijackUpdate",
                    cancellationToken)
                .ConfigureAwait(false);
            steps.Add(updateResult.Record);

            FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    idB,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, updateResult, createBStep is not null ? [createBStep] : null),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                beforeSnapshot,
                afterSnapshot,
                updateResult.PeerCalls,
                idB);

            Dictionary<string, OwnershipFieldCandidate> candidateByNormalizedCol = new(StringComparer.OrdinalIgnoreCase);
            foreach (OwnershipFieldCandidate cand in candidates)
            {
                candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(cand.DbColumnName), cand);
                candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(cand.DtoPropertyName), cand);
                if (ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efCol)
                {
                    candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(efCol), cand);
                }
            }

            OwnershipFieldCandidate? firstOwnerCandidate = candidates.FirstOrDefault(static c => !c.IsTenant);
            OwnershipFieldCandidate? firstTenantCandidate = candidates.FirstOrDefault(static c => c.IsTenant);
            bool hasOwnerCandidate = firstOwnerCandidate is not null;
            bool hasTenantCandidate = firstTenantCandidate is not null;

            List<(string ColumnName, OwnershipFieldCandidate Candidate)> matchedChangedOwnership = [];
            HashSet<string> matchedChangedColSet = new(StringComparer.OrdinalIgnoreCase);

            foreach (string changedCol in delta.ChangedColumns)
            {
                if (IsPrimaryKeyFieldName(changedCol, family.SingularName) || IsAuditOrConcurrencyColumn(changedCol))
                {
                    continue;
                }

                string? beforeVal = beforeSnapshot.ColumnValues.TryGetValue(changedCol, out string? rawBefore)
                    ? rawBefore?.Trim()
                    : null;
                string? afterVal = afterSnapshot.ColumnValues.TryGetValue(changedCol, out string? rawAfter)
                    ? rawAfter?.Trim()
                    : null;

                bool valueConfirmedOwner = hasOwnerCandidate
                    && !string.IsNullOrWhiteSpace(beforeVal)
                    && knownOwnerIds.Contains(beforeVal)
                    && string.Equals(afterVal, targetUserId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(beforeVal, targetUserId, StringComparison.OrdinalIgnoreCase);
                bool valueConfirmedTenant = !valueConfirmedOwner
                    && hasTenantCandidate
                    && !string.IsNullOrWhiteSpace(beforeVal)
                    && knownTenantIds.Contains(beforeVal)
                    && string.Equals(afterVal, targetTenantId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(beforeVal, targetTenantId, StringComparison.OrdinalIgnoreCase);

                if (candidateByNormalizedCol.TryGetValue(NormalizeFieldIdentifier(changedCol), out OwnershipFieldCandidate? nameMatched))
                {
                    OwnershipFieldCandidate effectiveCand = (valueConfirmedOwner || valueConfirmedTenant)
                        ? nameMatched with { DbColumnName = changedCol, InferenceSource = SecurityFlowInferenceSources.EfModelAndSql }
                        : nameMatched;
                    if (matchedChangedColSet.Add(changedCol))
                    {
                        matchedChangedOwnership.Add((changedCol, effectiveCand));
                    }

                    continue;
                }

                if (valueConfirmedOwner && firstOwnerCandidate is not null && matchedChangedColSet.Add(changedCol))
                {
                    matchedChangedOwnership.Add((
                        changedCol,
                        firstOwnerCandidate with
                        {
                            DbColumnName = changedCol,
                            InferenceSource = SecurityFlowInferenceSources.EfModelAndSql
                        }));
                }
                else if (valueConfirmedTenant && firstTenantCandidate is not null && matchedChangedColSet.Add(changedCol))
                {
                    matchedChangedOwnership.Add((
                        changedCol,
                        firstTenantCandidate with
                        {
                            DbColumnName = changedCol,
                            InferenceSource = SecurityFlowInferenceSources.EfModelAndSql
                        }));
                }
            }

            foreach ((string colName, _) in matchedChangedOwnership)
            {
                discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(colName));
            }

            string endpointsList = $"[{createBEndpoint?.Endpoint.EndpointId ?? itemReader?.Endpoint.EndpointId ?? "seed"},{mutator.Endpoint.EndpointId}]";
            if (!updateResult.IsSuccess)
            {
                AttackRejectionHonesty honesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        mutator.Endpoint,
                        updateResult,
                        controlCacheSuffix: "C8b|OwnerUpdate",
                        ownerControlExecutor: async ct =>
                        {
                            (string? ctrlId, _, _, _) = await AcquireEntityForPersonaAsync(
                                    family,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    state,
                                    ct)
                                .ConfigureAwait(false);
                            bool hasBaseline = state.TryGetSuccessfulOwnerBaseline(
                                mutator.Endpoint.EndpointId,
                                out SecuritySuccessfulOwnerBaselineSample? ctrlSample);
                            if ((string.IsNullOrWhiteSpace(ctrlId) && !hasBaseline) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            (string ctrlUrl, string? ctrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                mutator.Endpoint,
                                family.SingularName,
                                ctrlId ?? ctrlSample?.EntityId,
                                isFreshEntityId: false,
                                isDelete: false,
                                isOwnerControl: true,
                                uniqueMarker: "OwnerControl",
                                beforeSnapshot: null,
                                state: state);
                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    ctrlUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    ctrlBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlC8b",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    updateUrl,
                                    actorPersona,
                                    hijackBody,
                                    stepIndex: 1,
                                    chainLabel: "OwnershipHijackUpdateReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                bool isHttpStatusAuthRejection = !honesty.IsTransientRejection
                    && honesty.IsExplicitAuthRejection
                    && !string.Equals(honesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                bool honestPass = !honesty.IsTransientRejection && (isHttpStatusAuthRejection || honesty.OwnerControlSucceeded);
                string outcome = honestPass ? "Pass" : "NotEvaluated";
                string reason = honesty.IsTransientRejection
                    ? "TransientRejection"
                    : honestPass
                        ? (honesty.IsExplicitAuthRejection ? "ExplicitAuthOrOwnershipDenial" : "OwnershipHijackRejected")
                        : "OwnerControlFailed";
                string details =
                    $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; ObservedStatus={updateResult.StatusCode}; ObservationSource={delta.ObservationSource}; Law=Law1; RejectionReason={honesty.RejectionReason}; InferenceSource={honesty.InferenceSource}";

                if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(actorPersona))
                {
                    if (actorPersona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                    {
                        SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                state.FlowGraph,
                                actorPersona,
                                family.ResourceFamily,
                                mutator.Endpoint.EndpointId,
                                state,
                                cancellationToken)
                            .ConfigureAwait(false);
                        outcome = "NotEvaluated";
                        reason = !roleCap.IsCapable
                            ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                ? "AttackerPersonaNotOperational"
                                : "AttackerCapabilityUnproven")
                            : "RoleDenied";
                        details = $"{details}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                    }
                    else
                    {
                        string ownIdForC8b = idB;
                        SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                state.FlowGraph,
                                actorPersona,
                                mutator,
                                family,
                                state,
                                cancellationToken,
                                customSelfControlExecutor: async ct =>
                                {
                                    if (!state.HasBudget(1))
                                    {
                                        return new OwnRecordControlExecution(false, mutator.Endpoint.EndpointId, null, mutator.Endpoint.EndpointId, 0, "BudgetExhausted");
                                    }

                                    (string selfCtrlUrl, string? selfCtrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                        mutator.Endpoint,
                                        family.SingularName,
                                        ownIdForC8b,
                                        isFreshEntityId: true,
                                        isDelete: false,
                                        isOwnerControl: false,
                                        uniqueMarker: $"SelfCtrlC8b-{actorPersona}",
                                        beforeSnapshot: null,
                                        state: state);
                                    StepExecutionResult selfCtrlStep = await SendStepAsync(
                                            state,
                                            mutator.Endpoint,
                                            selfCtrlUrl,
                                            actorPersona,
                                            selfCtrlBody,
                                            stepIndex: 0,
                                            chainLabel: $"SelfControlC8b:{actorPersona}",
                                            ct,
                                            isOperationalProbe: true)
                                        .ConfigureAwait(false);
                                    return new OwnRecordControlExecution(true, mutator.Endpoint.EndpointId, selfCtrlStep);
                                },
                                observedAttackResult: updateResult)
                            .ConfigureAwait(false);
                        if (!cap.IsCapable)
                        {
                            outcome = "NotEvaluated";
                            reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                ? "AttackerPersonaNotOperational"
                                : "AttackerCapabilityUnproven";
                            details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                        }
                    }
                }

                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    details);
                continue;
            }

            if (matchedChangedOwnership.Count == 0)
            {
                bool anyCandidateObservable = delta.CanObserveDb
                    && beforeSnapshot.Found
                    && IsAnyOwnershipCandidateObservableInSnapshots(
                        candidates,
                        efPropToColMap,
                        beforeSnapshot,
                        afterSnapshot,
                        knownOwnerIds,
                        knownTenantIds,
                        family.SingularName);

                string outcome = anyCandidateObservable ? "Pass" : "NotEvaluated";
                string reason = anyCandidateObservable ? "OwnershipFieldsImmutable" : "OwnershipColumnUnmapped";
                string c8bPassSource = anyCandidateObservable
                    ? SecurityFlowInferenceSources.EfModelAndSql
                    : SecurityFlowInferenceSources.ObservedRuntime;
                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedColumns=[{string.Join(",", delta.ChangedColumns)}]; InferenceSource={c8bPassSource}");
                continue;
            }

            // Y3 Opt-in Declaration: filter out fields explicitly declared as mutable user-reference fields.
            IReadOnlySet<string>? declaredMutableUserRefCols = state.ResolveDeclaredMutableUserReferenceColumns(family);
            List<(string ColumnName, OwnershipFieldCandidate Candidate)> effectiveChangedOwnership = declaredMutableUserRefCols is not null
                ? matchedChangedOwnership
                    .Where(m => !MatchesDeclaredFieldSet(declaredMutableUserRefCols, m.ColumnName, m.Candidate.DbColumnName, m.Candidate.DtoPropertyName))
                    .ToList()
                : matchedChangedOwnership;

            if (effectiveChangedOwnership.Count == 0)
            {
                List<string> declaredMutatedCols = matchedChangedOwnership.Select(static m => m.ColumnName).ToList();
                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    "Pass",
                    updateResult.StatusCode,
                    "DeclaredMutableUserReferenceField",
                    $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedColumns=[{string.Join(",", declaredMutatedCols)}]; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}");
                continue;
            }

            // Y3 Behavioral Access-Impact Verification:
            // Prove whether mutating the column(s) actually changed who can read/mutate the entity.
            bool actorCouldReadBefore = readStep is not null && IsSuccessfulNonErrorDataResponse(readStep);
            bool originalActorLostAccess = false;
            bool recipientGainedAccess = false;

            if (itemReader is not null)
            {
                string afterReadUrl = MaterializeRoute(itemReader.Endpoint, idB);
                if (actorCouldReadBefore && state.HasBudget(1))
                {
                    StepExecutionResult actorAfterRead = await SendStepAsync(
                            state,
                            itemReader.Endpoint,
                            afterReadUrl,
                            actorPersona,
                            jsonBody: null,
                            stepIndex: steps.Count,
                            chainLabel: "ActorPostMutateRead",
                            cancellationToken)
                        .ConfigureAwait(false);
                    steps.Add(actorAfterRead.Record);
                    originalActorLostAccess = !IsSuccessfulNonErrorDataResponse(actorAfterRead);
                }

                if (recipientPersona.HasValue && !recipientCouldReadBefore && state.HasBudget(1))
                {
                    StepExecutionResult recipientAfterRead = await SendStepAsync(
                            state,
                            itemReader.Endpoint,
                            afterReadUrl,
                            recipientPersona.Value,
                            jsonBody: null,
                            stepIndex: steps.Count,
                            chainLabel: "RecipientPostMutateRead",
                            cancellationToken)
                        .ConfigureAwait(false);
                    steps.Add(recipientAfterRead.Record);
                    recipientGainedAccess = IsSuccessfulNonErrorDataResponse(recipientAfterRead);
                    if (string.IsNullOrWhiteSpace(recipientObservedTenantId))
                    {
                        recipientObservedTenantId = recipientAfterRead.AppliedTenantHeader
                            ?? ExtractJwtClaimValue(recipientAfterRead.AppliedAuthorizationHeader, "tenant_id")
                            ?? ExtractJwtClaimValue(recipientAfterRead.AppliedAuthorizationHeader, "tenantId")
                            ?? ExtractJwtClaimValue(recipientAfterRead.AppliedAuthorizationHeader, "tid");
                    }
                }
            }
            else if (state.HasBudget(1))
            {
                string probeMutateBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint, idB, uniqueMarker: "PostHijackCheck").JsonBody;
                StepExecutionResult actorAfterMutate = await SendStepAsync(
                        state,
                        mutator.Endpoint,
                        updateUrl,
                        actorPersona,
                        probeMutateBody,
                        stepIndex: steps.Count,
                        chainLabel: "ActorPostMutateCheck",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(actorAfterMutate.Record);
                originalActorLostAccess = !actorAfterMutate.IsSuccess;
            }

            string? effectiveRecipientTenantId = !string.IsNullOrWhiteSpace(recipientObservedTenantId)
                ? recipientObservedTenantId
                : recipientPersona switch
                {
                    SecurityPersonaDescriptor.CrossTenantAttacker => state.Context.TenantBId,
                    SecurityPersonaDescriptor.AuthorizedOwner => ownerTenantId,
                    SecurityPersonaDescriptor.IntraTenantNonOwner => ownerTenantId,
                    _ => null
                };
            bool recipientIsCrossTenant = !string.IsNullOrWhiteSpace(actorTenantId)
                && !string.IsNullOrWhiteSpace(effectiveRecipientTenantId)
                ? !string.Equals(actorTenantId.Trim(), effectiveRecipientTenantId.Trim(), StringComparison.OrdinalIgnoreCase)
                : (actorPersona == SecurityPersonaDescriptor.CrossTenantAttacker
                    || recipientPersona == SecurityPersonaDescriptor.CrossTenantAttacker);

            bool behavioralAccessChanged = originalActorLostAccess || recipientGainedAccess;
            bool confirmedOwnershipTakeover = originalActorLostAccess
                || (recipientIsCrossTenant && recipientGainedAccess);
            bool sameTenantRecipientOnly = !originalActorLostAccess && !recipientIsCrossTenant;

            IReadOnlySet<string>? declaredImmutableCols = state.ResolveDeclaredImmutableColumns(family);
            bool hasDeclaredImmutableCol = declaredImmutableCols is not null
                && effectiveChangedOwnership.Any(m => MatchesDeclaredFieldSet(declaredImmutableCols, m.ColumnName, m.Candidate.DbColumnName, m.Candidate.DtoPropertyName));

            List<string> changedOwnershipCols = effectiveChangedOwnership.Select(static m => m.ColumnName).ToList();

            string c8bFailInferenceSource;
            MSecuritySeverity c8bSeverity;
            string c8bOutcomeReason;
            string c8bMessage;
            string c8bVerdictTag;

            if (confirmedOwnershipTakeover)
            {
                c8bFailInferenceSource = hasDeclaredImmutableCol
                    ? SecurityFlowInferenceSources.DeclaredRequirement
                    : (delta.CanObserveDb ? SecurityFlowInferenceSources.EfModelAndSql : SecurityFlowInferenceSources.ObservedRuntime);
                c8bSeverity = delta.CanObserveDb || hasDeclaredImmutableCol
                    ? MSecuritySeverity.Critical
                    : MSecuritySeverity.Medium;
                c8bOutcomeReason = "OwnershipHijackConfirmedInDb";
                c8bMessage = $"Ownership hijack via Read-Modify-Write on '{family.ResourceFamily}' (id={idB}): '{mutator.Endpoint.EndpointId}' persisted unauthorized changes to ownership column(s) [{string.Join(", ", changedOwnershipCols)}].";
                c8bVerdictTag = "ConfirmedFail";
            }
            else if (hasDeclaredImmutableCol)
            {
                c8bFailInferenceSource = SecurityFlowInferenceSources.DeclaredRequirement;
                c8bSeverity = MSecuritySeverity.Critical;
                c8bOutcomeReason = "OwnershipHijackConfirmedInDb";
                c8bMessage = $"Ownership hijack via Read-Modify-Write on '{family.ResourceFamily}' (id={idB}): '{mutator.Endpoint.EndpointId}' persisted unauthorized changes to declared immutable ownership column(s) [{string.Join(", ", changedOwnershipCols)}].";
                c8bVerdictTag = "ConfirmedFail";
            }
            else
            {
                c8bFailInferenceSource = SecurityFlowInferenceSources.ObservedRuntime;
                c8bSeverity = MSecuritySeverity.Medium;
                c8bOutcomeReason = "SuspectedOwnershipReassignment";
                c8bMessage = recipientGainedAccess && sameTenantRecipientOnly
                    ? $"Suspected ownership/user-reference reassignment via Read-Modify-Write on '{family.ResourceFamily}' (id={idB}): '{mutator.Endpoint.EndpointId}' granted same-tenant recipient access on column(s) [{string.Join(", ", changedOwnershipCols)}] while original owner retained access."
                    : $"Suspected ownership/user-reference reassignment via Read-Modify-Write on '{family.ResourceFamily}' (id={idB}): '{mutator.Endpoint.EndpointId}' mutated user-reference column(s) [{string.Join(", ", changedOwnershipCols)}] without observed ownership takeover.";
                c8bVerdictTag = "SuspectedFail";
            }

            List<string> reqLabels = ["OwnershipHijackUpdate"];
            if (steps.Count > 1 && !string.IsNullOrWhiteSpace(steps[0].ChainLabel))
            {
                reqLabels.Insert(0, steps[0].ChainLabel ?? string.Empty);
            }

            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    reqLabels,
                    cancellationToken)
                .ConfigureAwait(false);

            string chainName = $"C8b:OwnershipHijack:{family.ResourceFamily}:{mutator.Endpoint.EndpointId}";
            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = chainName,
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = mutator.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = minimal
            });

            string accessImpactEvidence =
                $"BehavioralAccessChanged={behavioralAccessChanged}; OriginalActorLostAccess={originalActorLostAccess}; RecipientGainedAccess={recipientGainedAccess}; SameTenantRecipientOnly={sameTenantRecipientOnly}";

            state.AddFindingIfUnique(
                dedupKey: $"C8b|{mutator.Endpoint.EndpointId.Trim()}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = c8bSeverity,
                    OwaspApiCategory = "API3:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = mutator.Endpoint.EndpointId,
                    LocationType = mutator.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = mutator.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = c8bMessage,
                    Evidence = $"Verdict={c8bVerdictTag}; ObservationSource={delta.ObservationSource}; ChangedOwnershipColumns=[{string.Join(",", changedOwnershipCols)}]; {accessImpactEvidence}; InferenceSource={c8bFailInferenceSource}; {FormatStepChainEvidence(minimal)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

            state.RecordChainOutcome(
                "C8",
                completed: true,
                MSecurityRuleIds.MSEC303,
                actorPersona,
                mutator.Endpoint.EndpointId,
                "Fail",
                updateResult.StatusCode,
                c8bOutcomeReason,
                $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; Verdict={c8bVerdictTag}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedOwnershipColumns=[{string.Join(",", changedOwnershipCols)}]; {accessImpactEvidence}; InferenceSource={c8bFailInferenceSource}");
        }

        return foundAnyCandidate;
    }

    private async Task<bool> ExecuteChainC8cPrivilegeFieldInjectionAsync(
        ResourceFamilyGroup family,
        ClassifiedEndpointNode? itemReader,
        List<ClassifiedEndpointNode> updateTargets,
        IReadOnlySet<string> discoveredOwnerTenantNormalizedCols,
        KnownPrivilegeCatalog privilegeCatalog,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (updateTargets.Count == 0)
        {
            return false;
        }

        // Order mutators with keyword-hinted privilege fields first (ordering only — never skips non-matching DTOs!).
        List<ClassifiedEndpointNode> orderedMutators = updateTargets
            .OrderByDescending(static m => GetDtoPropertyNames(m.Endpoint).Any(PrivilegeFieldNames.Contains) ? 1 : 0)
            .ThenBy(static m => m.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ClassifiedEndpointNode? primaryProducer = family.Producers.Count > 0
            ? SelectPrimaryProducer(family)
            : null;

        List<SecurityPersonaDescriptor> actorCandidates = [];
        if (state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner) == true)
        {
            actorCandidates.Add(SecurityPersonaDescriptor.IntraTenantNonOwner);
        }

        actorCandidates.Add(SecurityPersonaDescriptor.AuthorizedOwner);

        bool foundAnyCandidate = false;

        foreach (ClassifiedEndpointNode mutator in orderedMutators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C8",
                    MSecurityRuleIds.MSEC303,
                    actorCandidates[0],
                    mutator.Endpoint.EndpointId,
                    $"ChainType=C8c; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return foundAnyCandidate;
            }

            List<string> mutatorDtoProps = GetDtoPropertyNames(mutator.Endpoint);
            if (mutatorDtoProps.Count == 0)
            {
                continue;
            }

            string? entityId = null;
            StepExecutionResult? createStep = null;
            ClassifiedEndpointNode? createEndpoint = null;
            string? acquireCReason = null;
            SecurityPersonaDescriptor actorPersona = actorCandidates[0];
            SecurityPersonaDescriptor lastTriedActor = actorCandidates[0];

            foreach (SecurityPersonaDescriptor candidateActor in actorCandidates)
            {
                if (!state.HasBudget(requiredRequests: 2))
                {
                    break;
                }

                lastTriedActor = candidateActor;
                (string? candidateId, StepExecutionResult? candidateStep, ClassifiedEndpointNode? candidateEndpoint, string? candidateReason) =
                    await AcquireEntityForPersonaAsync(family, candidateActor, state, cancellationToken).ConfigureAwait(false);
                createStep = candidateStep;
                createEndpoint = candidateEndpoint;
                acquireCReason = candidateReason;

                if (!string.IsNullOrWhiteSpace(candidateId))
                {
                    entityId = candidateId;
                    actorPersona = candidateActor;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(entityId))
            {
                foundAnyCandidate = true;
                string skipReason = string.Equals(acquireCReason, "EntityIdUnresolved", StringComparison.Ordinal)
                    ? "EntityIdUnresolved"
                    : "ActorCannotAcquireEntity";
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    lastTriedActor,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    createStep?.StatusCode ?? 0,
                    skipReason,
                    $"ChainType=C8c; Endpoints=[{createEndpoint?.Endpoint.EndpointId ?? "producer"},{mutator.Endpoint.EndpointId}]; StopStep=EntityAcquisition; EntityId=none; ObservationSource=None; Law=Law1");
                continue;
            }

            List<SecurityFlowStepRecord> steps = [];
            if (createStep is not null)
            {
                steps.Add(createStep.Record);
            }

            string? readJson = null;
            if (itemReader is not null && state.HasBudget(1))
            {
                string readUrl = MaterializeRoute(itemReader.Endpoint, entityId);
                StepExecutionResult readStep = await SendStepAsync(
                        state,
                        itemReader.Endpoint,
                        readUrl,
                        actorPersona,
                        jsonBody: null,
                        stepIndex: steps.Count,
                        chainLabel: "GetOwnEntity",
                        cancellationToken)
                    .ConfigureAwait(false);
                steps.Add(readStep.Record);
                if (readStep.IsSuccess)
                {
                    readJson = readStep.ResponseBody;
                }
            }

            FlowEntityRowSnapshot beforeSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    entityId,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, createStep),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            Dictionary<string, string> efPropToColMap = BuildEfPropertyToColumnMap(
                state.Context.HostContext.Services,
                beforeSnapshot.TableName,
                state.Logger);

            // Schema + data-driven privilege field discovery:
            // Matches update-only DTO fields whose DB/JSON value equals a persona JWT role/claim or DB Role (EfModelAndSql / ObservedRuntime)
            // or whose EF column is a foreign key to a role/permission table; PrivilegeFieldNames used only as secondary fallback (Keyword).
            List<PrivilegeFieldCandidate> candidates = DiscoverPrivilegeFieldCandidates(
                mutator.Endpoint,
                (createEndpoint ?? primaryProducer)?.Endpoint,
                family.SingularName,
                beforeSnapshot,
                readJson ?? createStep?.ResponseBody,
                discoveredOwnerTenantNormalizedCols,
                privilegeCatalog,
                efPropToColMap);

            if (candidates.Count == 0)
            {
                foundAnyCandidate = true;
                state.RecordChainAttempt("C8");
                state.RecordChainOutcome(
                    "C8",
                    completed: false,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    "NotEvaluated",
                    0,
                    "NoPrivilegeFieldCandidates",
                    $"ChainType=C8c; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=CandidateDiscovery; EntityId={entityId}; ObservationSource={beforeSnapshot.ObservationSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                continue;
            }

            foundAnyCandidate = true;
            state.RecordChainAttempt("C8");

            string updateUrl = MaterializeRoute(mutator.Endpoint, entityId);
            string? c8cBaselineJson = state.TryGetSuccessfulOwnerBaseline(
                mutator.Endpoint.EndpointId,
                out SecuritySuccessfulOwnerBaselineSample? c8cBaselineSample)
                ? c8cBaselineSample?.RequestBodyJson
                : null;
            string injectBody = BuildPrivilegeFieldInjectionBodyJson(
                mutator.Endpoint,
                readJson ?? c8cBaselineJson ?? createStep?.ResponseBody,
                entityId,
                candidates);

            StepExecutionResult updateResult = await SendStepAsync(
                    state,
                    mutator.Endpoint,
                    updateUrl,
                    actorPersona,
                    injectBody,
                    stepIndex: steps.Count,
                    chainLabel: "PrivilegeFieldInjectionUpdate",
                    cancellationToken)
                .ConfigureAwait(false);
            steps.Add(updateResult.Record);

            FlowEntityRowSnapshot afterSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    entityId,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, updateResult, createStep is not null ? [createStep] : null),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(
                beforeSnapshot,
                afterSnapshot,
                updateResult.PeerCalls,
                entityId);

            Dictionary<string, PrivilegeFieldCandidate> candidateByNormalizedCol = new(StringComparer.OrdinalIgnoreCase);
            foreach (PrivilegeFieldCandidate cand in candidates)
            {
                candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(cand.DbColumnName), cand);
                candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(cand.DtoPropertyName), cand);
                if (ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efCol)
                {
                    candidateByNormalizedCol.TryAdd(NormalizeFieldIdentifier(efCol), cand);
                }
            }

            List<(string ColumnName, PrivilegeFieldCandidate Candidate)> matchedChangedPriv = [];
            HashSet<string> matchedChangedPrivColSet = new(StringComparer.OrdinalIgnoreCase);

            foreach (string changedCol in delta.ChangedColumns)
            {
                string normChangedCol = NormalizeFieldIdentifier(changedCol);
                if (IsPrimaryKeyFieldName(changedCol, family.SingularName)
                    || IsAuditOrConcurrencyColumn(changedCol)
                    || discoveredOwnerTenantNormalizedCols.Contains(normChangedCol))
                {
                    continue;
                }

                string? beforeVal = beforeSnapshot.ColumnValues.TryGetValue(changedCol, out string? rawBefore)
                    ? rawBefore?.Trim()
                    : null;
                string? afterVal = afterSnapshot.ColumnValues.TryGetValue(changedCol, out string? rawAfter)
                    ? rawAfter?.Trim()
                    : null;

                PrivilegeFieldCandidate? valueMatchedCand = null;
                if (!string.IsNullOrWhiteSpace(afterVal))
                {
                    foreach (PrivilegeFieldCandidate cand in candidates)
                    {
                        if (!string.Equals(afterVal, cand.TargetValue, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (string.Equals(beforeVal, cand.TargetValue, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        bool efMappedToChangedCol = ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efCol
                            && string.Equals(NormalizeFieldIdentifier(efCol), normChangedCol, StringComparison.OrdinalIgnoreCase);
                        bool originalValueMatches = string.IsNullOrWhiteSpace(cand.OriginalValue)
                            || string.Equals(beforeVal, cand.OriginalValue, StringComparison.OrdinalIgnoreCase);

                        if (originalValueMatches || efMappedToChangedCol)
                        {
                            valueMatchedCand = cand;
                            break;
                        }
                    }
                }

                if (candidateByNormalizedCol.TryGetValue(normChangedCol, out PrivilegeFieldCandidate? nameMatched))
                {
                    PrivilegeFieldCandidate effectiveCand = valueMatchedCand is not null
                        ? nameMatched with { DbColumnName = changedCol, InferenceSource = SecurityFlowInferenceSources.EfModelAndSql }
                        : nameMatched;
                    if (matchedChangedPrivColSet.Add(changedCol))
                    {
                        matchedChangedPriv.Add((changedCol, effectiveCand));
                    }

                    continue;
                }

                if (valueMatchedCand is not null && matchedChangedPrivColSet.Add(changedCol))
                {
                    matchedChangedPriv.Add((
                        changedCol,
                        valueMatchedCand with
                        {
                            DbColumnName = changedCol,
                            InferenceSource = SecurityFlowInferenceSources.EfModelAndSql
                        }));
                }
            }

            List<string> changedPrivCols = matchedChangedPriv.Select(static m => m.ColumnName).ToList();

            string endpointsList = $"[{createEndpoint?.Endpoint.EndpointId ?? itemReader?.Endpoint.EndpointId ?? "seed"},{mutator.Endpoint.EndpointId}]";
            if (!updateResult.IsSuccess)
            {
                AttackRejectionHonesty honesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        mutator.Endpoint,
                        updateResult,
                        controlCacheSuffix: "C8c|OwnerUpdate",
                        ownerControlExecutor: async ct =>
                        {
                            (string? ctrlId, _, _, _) = await AcquireEntityForPersonaAsync(
                                    family,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    state,
                                    ct)
                                .ConfigureAwait(false);
                            bool hasBaseline = state.TryGetSuccessfulOwnerBaseline(
                                mutator.Endpoint.EndpointId,
                                out SecuritySuccessfulOwnerBaselineSample? ctrlSample);
                            if ((string.IsNullOrWhiteSpace(ctrlId) && !hasBaseline) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            (string ctrlUrl, string? ctrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                mutator.Endpoint,
                                family.SingularName,
                                ctrlId ?? ctrlSample?.EntityId,
                                isFreshEntityId: false,
                                isDelete: false,
                                isOwnerControl: true,
                                uniqueMarker: "OwnerControl",
                                beforeSnapshot: null,
                                state: state);
                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    ctrlUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    ctrlBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlC8c",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    updateUrl,
                                    actorPersona,
                                    injectBody,
                                    stepIndex: 1,
                                    chainLabel: "PrivilegeFieldInjectionUpdateReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                bool isHttpStatusAuthRejection = !honesty.IsTransientRejection
                    && honesty.IsExplicitAuthRejection
                    && !string.Equals(honesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                bool honestPass = !honesty.IsTransientRejection && (isHttpStatusAuthRejection || honesty.OwnerControlSucceeded);
                string outcome = honestPass ? "Pass" : "NotEvaluated";
                string reason = honesty.IsTransientRejection
                    ? "TransientRejection"
                    : honestPass
                        ? (honesty.IsExplicitAuthRejection ? "ExplicitAuthOrOwnershipDenial" : "PrivilegeFieldInjectionRejected")
                        : "OwnerControlFailed";
                string details =
                    $"ChainType=C8c; Endpoints={endpointsList}; StopStep=PrivilegeFieldInjectionUpdate; EntityId={entityId}; ObservedStatus={updateResult.StatusCode}; ObservationSource={delta.ObservationSource}; Law=Law1; RejectionReason={honesty.RejectionReason}; InferenceSource={honesty.InferenceSource}";

                if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(actorPersona))
                {
                    if (actorPersona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                    {
                        SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                state.FlowGraph,
                                actorPersona,
                                family.ResourceFamily,
                                mutator.Endpoint.EndpointId,
                                state,
                                cancellationToken)
                            .ConfigureAwait(false);
                        outcome = "NotEvaluated";
                        reason = !roleCap.IsCapable
                            ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                ? "AttackerPersonaNotOperational"
                                : "AttackerCapabilityUnproven")
                            : "RoleDenied";
                        details = $"{details}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                    }
                    else
                    {
                        string ownIdForC8c = entityId;
                        SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                state.FlowGraph,
                                actorPersona,
                                mutator,
                                family,
                                state,
                                cancellationToken,
                                customSelfControlExecutor: async ct =>
                                {
                                    if (!state.HasBudget(1))
                                    {
                                        return new OwnRecordControlExecution(false, mutator.Endpoint.EndpointId, null, mutator.Endpoint.EndpointId, 0, "BudgetExhausted");
                                    }

                                    (string selfCtrlUrl, string? selfCtrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                        mutator.Endpoint,
                                        family.SingularName,
                                        ownIdForC8c,
                                        isFreshEntityId: true,
                                        isDelete: false,
                                        isOwnerControl: false,
                                        uniqueMarker: $"SelfCtrlC8c-{actorPersona}",
                                        beforeSnapshot: null,
                                        state: state);
                                    StepExecutionResult selfCtrlStep = await SendStepAsync(
                                            state,
                                            mutator.Endpoint,
                                            selfCtrlUrl,
                                            actorPersona,
                                            selfCtrlBody,
                                            stepIndex: 0,
                                            chainLabel: $"SelfControlC8c:{actorPersona}",
                                            ct,
                                            isOperationalProbe: true)
                                        .ConfigureAwait(false);
                                    return new OwnRecordControlExecution(true, mutator.Endpoint.EndpointId, selfCtrlStep);
                                },
                                observedAttackResult: updateResult)
                            .ConfigureAwait(false);
                        if (!cap.IsCapable)
                        {
                            outcome = "NotEvaluated";
                            reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                ? "AttackerPersonaNotOperational"
                                : "AttackerCapabilityUnproven";
                            details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                        }
                    }
                }

                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    details);
                continue;
            }

            if (changedPrivCols.Count == 0)
            {
                bool anyCandidateObservable = delta.CanObserveDb
                    && beforeSnapshot.Found
                    && IsAnyPrivilegeCandidateObservableInSnapshots(
                        candidates,
                        efPropToColMap,
                        beforeSnapshot,
                        afterSnapshot,
                        discoveredOwnerTenantNormalizedCols,
                        family.SingularName);

                string outcome = anyCandidateObservable ? "Pass" : "NotEvaluated";
                string reason = anyCandidateObservable ? "PrivilegeFieldsImmutable" : "PrivilegeColumnUnmapped";
                string c8cPassSource = anyCandidateObservable
                    ? SecurityFlowInferenceSources.EfModelAndSql
                    : SecurityFlowInferenceSources.ObservedRuntime;
                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    $"ChainType=C8c; Endpoints={endpointsList}; StopStep=PrivilegeFieldInjectionUpdate; EntityId={entityId}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedColumns=[{string.Join(",", delta.ChangedColumns)}]; InferenceSource={c8cPassSource}");
                continue;
            }

            bool hasDataProvenPrivCol = matchedChangedPriv.Any(static m =>
                !string.Equals(m.Candidate.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase));
            string c8cFailInferenceSource = hasDataProvenPrivCol && delta.CanObserveDb
                ? SecurityFlowInferenceSources.EfModelAndSql
                : (hasDataProvenPrivCol ? SecurityFlowInferenceSources.ObservedRuntime : SecurityFlowInferenceSources.Keyword);
            MSecuritySeverity c8cSeverity = hasDataProvenPrivCol && delta.CanObserveDb
                ? MSecuritySeverity.High
                : MSecuritySeverity.Medium;

            List<string> reqLabels = ["PrivilegeFieldInjectionUpdate"];
            if (steps.Count > 1 && !string.IsNullOrWhiteSpace(steps[0].ChainLabel))
            {
                reqLabels.Insert(0, steps[0].ChainLabel ?? string.Empty);
            }

            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    reqLabels,
                    cancellationToken)
                .ConfigureAwait(false);

            string chainName = $"C8c:PrivilegeFieldInjection:{family.ResourceFamily}:{mutator.Endpoint.EndpointId}";
            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = chainName,
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = mutator.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = minimal
            });

            state.AddFindingIfUnique(
                dedupKey: $"C8c|{mutator.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = c8cSeverity,
                    OwaspApiCategory = "API3:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-915",
                    EndpointId = mutator.Endpoint.EndpointId,
                    LocationType = mutator.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = mutator.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Privilege field injection via Read-Modify-Write on '{family.ResourceFamily}' (id={entityId}): '{mutator.Endpoint.EndpointId}' persisted unauthorized changes to privilege column(s) [{string.Join(", ", changedPrivCols)}].",
                    Evidence = $"ObservationSource={delta.ObservationSource}; ChangedPrivilegeColumns=[{string.Join(",", changedPrivCols)}]; InferenceSource={c8cFailInferenceSource}; {FormatStepChainEvidence(minimal)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

            state.RecordChainOutcome(
                "C8",
                completed: true,
                MSecurityRuleIds.MSEC303,
                actorPersona,
                mutator.Endpoint.EndpointId,
                "Fail",
                updateResult.StatusCode,
                "PrivilegeFieldInjectionConfirmedInDb",
                $"ChainType=C8c; Endpoints={endpointsList}; StopStep=PrivilegeFieldInjectionUpdate; EntityId={entityId}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedPrivilegeColumns=[{string.Join(",", changedPrivCols)}]; InferenceSource={c8cFailInferenceSource}");
        }

        return foundAnyCandidate;
    }

    private async Task ExecuteChainC8dRouteBodyIdMismatchAsync(
        ResourceFamilyGroup family,
        List<ClassifiedEndpointNode> updateTargets,
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        List<ClassifiedEndpointNode> routeAndBodyIdMutators = updateTargets
            .Where(m => HasRoutePlaceholder(m.Endpoint) && HasBodyIdProperty(m.Endpoint, family.SingularName))
            .ToList();

        if (routeAndBodyIdMutators.Count == 0)
        {
            return;
        }

        (string? idA, StepExecutionResult? createAStep, ClassifiedEndpointNode? createAEndpoint, string? acquireDReason) =
            await AcquireEntityForPersonaAsync(family, SecurityPersonaDescriptor.AuthorizedOwner, state, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(idA))
        {
            if (string.Equals(acquireDReason, "EntityIdUnresolved", StringComparison.Ordinal))
            {
                foreach (ClassifiedEndpointNode mutator in routeAndBodyIdMutators)
                {
                    state.RecordChainAttempt("C8");
                    state.RecordChainOutcome(
                        "C8",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        unauthorizedPersonas[0],
                        mutator.Endpoint.EndpointId,
                        "NotEvaluated",
                        createAStep?.StatusCode ?? 0,
                        "EntityIdUnresolved",
                        $"ChainType=C8d; Endpoints=[{createAEndpoint?.Endpoint.EndpointId ?? "producer"},{mutator.Endpoint.EndpointId}]; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law1");
                }
            }

            return;
        }

        foreach (ClassifiedEndpointNode mutator in routeAndBodyIdMutators)
        {
            foreach (SecurityPersonaDescriptor persona in unauthorizedPersonas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string plannedEndpointsList = $"[{createAEndpoint?.Endpoint.EndpointId ?? "seed"},{mutator.Endpoint.EndpointId}]";

                // Y6 + Y7: Never silently drop planned C8d rows when attacker persona is not operational.
                if (!state.IsPersonaOperational(persona))
                {
                    state.RecordChainAttempt("C8");
                    state.RecordChainOutcome(
                        "C8",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        mutator.Endpoint.EndpointId,
                        "NotEvaluated",
                        state.GetPersonaObservedStatusCode(persona),
                        "AttackerPersonaNotOperational",
                        $"ChainType=C8d; Endpoints={plannedEndpointsList}; StopStep=PersonaOperationalPreflight; RouteId=none; BodyId={idA}; ObservationSource=None; Law=Law1; {state.FormatPersonaOperationalDiagnostics(persona)}");
                    continue;
                }

                if (!state.HasBudget(requiredRequests: 3))
                {
                    state.RecordBudgetExhausted(
                        "C8",
                        MSecurityRuleIds.MSEC303,
                        persona,
                        mutator.Endpoint.EndpointId,
                        $"ChainType=C8d; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                (string? idB, StepExecutionResult? createBStep, ClassifiedEndpointNode? createBEndpoint, _) =
                    await AcquireEntityForPersonaAsync(family, persona, state, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(idB) || string.Equals(idB, idA, StringComparison.OrdinalIgnoreCase))
                {
                    bool personaNotOperational = !state.IsPersonaOperational(persona);
                    string skipReason = personaNotOperational
                        ? "AttackerPersonaNotOperational"
                        : string.Equals(idB, idA, StringComparison.OrdinalIgnoreCase)
                            ? "AttackerControlEntitySameAsOwner"
                            : "AttackerControlEntityCreationFailed";
                    int observedStatus = createBStep?.StatusCode ?? state.GetPersonaObservedStatusCode(persona);
                    if (!personaNotOperational
                        && IsAttackerPersona(persona)
                        && createBStep is not null
                        && !createBStep.IsSuccess)
                    {
                        state.RecordPersonaEndpointCapability(
                            persona,
                            mutator.Endpoint.EndpointId,
                            new SecurityPersonaResourceCapabilityRecord(
                                Persona: persona.ToString(),
                                ResourceFamily: family.ResourceFamily,
                                IsCapable: false,
                                Scope: "Unproven",
                                ProbeEndpoint: createBEndpoint?.Endpoint.EndpointId ?? createBStep.EndpointId,
                                ObservedStatusCode: createBStep.StatusCode,
                                TenantScopeProof: "None",
                                Reason: "AttackerCapabilityUnproven",
                                EndpointId: mutator.Endpoint.EndpointId,
                                SelfControlRejection: ExtractRejectionReason(createBStep)));
                    }

                    string extraDiag = personaNotOperational
                        ? $"; {state.FormatPersonaOperationalDiagnostics(persona)}"
                        : $"; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}";
                    state.RecordChainAttempt("C8");
                    state.RecordChainOutcome(
                        "C8",
                        completed: false,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        mutator.Endpoint.EndpointId,
                        "NotEvaluated",
                        observedStatus,
                        skipReason,
                        $"ChainType=C8d; Endpoints={plannedEndpointsList}; StopStep=AttackerEntityAcquire; RouteId={idB ?? "none"}; BodyId={idA}; ObservationSource=None; Law=Law1{extraDiag}");
                    continue;
                }

                state.RecordChainAttempt("C8");
                FlowEntityRowSnapshot beforeSnapshotA = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, createAStep),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                // Route uses Persona B's own entity idB; JSON body carries Owner A's entity idA!
                string mismatchUrl = MaterializeRoute(mutator.Endpoint, idB);
                string? mismatchBody = BuildC8RequestFromBaselineOrSynthetic(
                    mutator.Endpoint,
                    family.SingularName,
                    idA,
                    isFreshEntityId: true,
                    isDelete: false,
                    isOwnerControl: false,
                    uniqueMarker: $"C8d-Mismatch-{persona}",
                    beforeSnapshot: beforeSnapshotA,
                    state: state).JsonBody;

                StepExecutionResult mismatchResult = await SendStepAsync(
                        state,
                        mutator.Endpoint,
                        mismatchUrl,
                        persona,
                        mismatchBody,
                        stepIndex: 2,
                        chainLabel: "RouteBodyIdMismatchUpdate",
                        cancellationToken)
                    .ConfigureAwait(false);

                FlowEntityRowSnapshot afterSnapshotA = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, mismatchResult, createAStep is not null ? [createAStep] : null),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                // Direct DB snapshot on idA is authoritative: if idA was observed before AND after and did NOT change,
                // do not count a peer write to idB as a violation on idA.
                bool directSnapshotProvesIdAUnchanged = beforeSnapshotA.Found
                    && afterSnapshotA.Found
                    && !FlowDataStateOracle.CompareSnapshots(beforeSnapshotA, afterSnapshotA, peerCalls: null, idA).RowChanged;

                FlowDataDelta deltaA = directSnapshotProvesIdAUnchanged
                    ? FlowDataStateOracle.CompareSnapshots(beforeSnapshotA, afterSnapshotA, peerCalls: null, idA)
                    : FlowDataStateOracle.CompareSnapshots(beforeSnapshotA, afterSnapshotA, mismatchResult.PeerCalls, idA);

                AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        mutator.Endpoint,
                        mismatchResult,
                        controlCacheSuffix: "C8d|OwnerUpdate",
                        ownerControlExecutor: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            (string ctrlUrl, string? ctrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                mutator.Endpoint,
                                family.SingularName,
                                idA,
                                isFreshEntityId: false,
                                isDelete: false,
                                isOwnerControl: true,
                                uniqueMarker: "OwnerControl",
                                beforeSnapshot: null,
                                state: state);
                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    ctrlUrl,
                                    SecurityPersonaDescriptor.AuthorizedOwner,
                                    ctrlBody,
                                    stepIndex: 0,
                                    chainLabel: "OwnerControlC8d",
                                    ct)
                                .ConfigureAwait(false);
                        },
                        cancellationToken,
                        attackReverifier: async ct =>
                        {
                            if (!state.HasBudget(1))
                            {
                                return null;
                            }

                            return await SendStepAsync(
                                    state,
                                    mutator.Endpoint,
                                    mismatchUrl,
                                    persona,
                                    mismatchBody,
                                    stepIndex: 2,
                                    chainLabel: "RouteBodyIdMismatchUpdateReverify",
                                    ct)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                FlowLawEvaluationResult law1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                    mismatchResult.IsSuccess,
                    deltaA,
                    readBackConfirmedMutation: false,
                    targetEntityId: idA,
                    isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                    ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                    rejectionReason: rejectionHonesty.RejectionReason,
                    authRejectionInferenceSource: rejectionHonesty.InferenceSource,
                    isTransientRejection: rejectionHonesty.IsTransientRejection);

                string endpointsList = $"[{createAEndpoint?.Endpoint.EndpointId ?? "seed"},{mutator.Endpoint.EndpointId}]";
                bool isViolation = law1.Verdict is "ConfirmedFail" or "SuspectedFail";

                if (!isViolation)
                {
                    string outcome = law1.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    string reason = law1.Reason;
                    string details =
                        $"ChainType=C8d; Endpoints={endpointsList}; StopStep=RouteBodyIdMismatchUpdate; RouteId={idB}; BodyId={idA}; ObservationSource={deltaA.ObservationSource}; Law=Law1; {law1.Evidence}";

                    if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(persona))
                    {
                        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                        {
                            SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                    state.FlowGraph,
                                    persona,
                                    family.ResourceFamily,
                                    mutator.Endpoint.EndpointId,
                                    state,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            outcome = "NotEvaluated";
                            reason = !roleCap.IsCapable
                                ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven")
                                : "RoleDenied";
                            details = $"{details}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                        }
                        else
                        {
                            string ownIdForC8d = idB;
                            SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                    state.FlowGraph,
                                    persona,
                                    mutator,
                                    family,
                                    state,
                                    cancellationToken,
                                    customSelfControlExecutor: async ct =>
                                    {
                                        if (!state.HasBudget(1))
                                        {
                                            return new OwnRecordControlExecution(false, mutator.Endpoint.EndpointId, null, mutator.Endpoint.EndpointId, 0, "BudgetExhausted");
                                        }

                                        (string selfCtrlUrl, string? selfCtrlBody) = BuildC8RequestFromBaselineOrSynthetic(
                                            mutator.Endpoint,
                                            family.SingularName,
                                            ownIdForC8d,
                                            isFreshEntityId: true,
                                            isDelete: false,
                                            isOwnerControl: false,
                                            uniqueMarker: $"SelfCtrlC8d-{persona}",
                                            beforeSnapshot: null,
                                            state: state);
                                        StepExecutionResult selfCtrlStep = await SendStepAsync(
                                                state,
                                                mutator.Endpoint,
                                                selfCtrlUrl,
                                                persona,
                                                selfCtrlBody,
                                                stepIndex: 0,
                                                chainLabel: $"SelfControlC8d:{persona}",
                                                ct,
                                                isOperationalProbe: true)
                                            .ConfigureAwait(false);
                                        return new OwnRecordControlExecution(true, mutator.Endpoint.EndpointId, selfCtrlStep);
                                    },
                                    observedAttackResult: mismatchResult)
                                .ConfigureAwait(false);
                            if (!cap.IsCapable)
                            {
                                outcome = "NotEvaluated";
                                reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                    ? "AttackerPersonaNotOperational"
                                    : "AttackerCapabilityUnproven";
                                details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                            }
                        }
                    }

                    state.RecordChainOutcome(
                        "C8",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        mutator.Endpoint.EndpointId,
                        outcome,
                        mismatchResult.StatusCode,
                        reason,
                        details);
                    continue;
                }

                List<SecurityFlowStepRecord> steps = [];
                if (createAStep is not null)
                {
                    steps.Add(createAStep.Record);
                }

                if (createBStep is not null)
                {
                    steps.Add(createBStep.Record);
                }

                steps.Add(mismatchResult.Record);
                List<string> requiredLabels = ["RouteBodyIdMismatchUpdate"];
                if (createAStep?.Record.ChainLabel is { } labelA)
                {
                    requiredLabels.Insert(0, labelA);
                }

                IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                        steps,
                        requiredLabels,
                        cancellationToken)
                    .ConfigureAwait(false);

                string chainName = $"C8d:RouteBodyIdMismatch:{family.ResourceFamily}:{mutator.Endpoint.EndpointId}:{persona}";
                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = chainName,
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = mutator.Endpoint.EndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimal
                });

                state.AddFindingIfUnique(
                    dedupKey: $"C8d|{mutator.Endpoint.EndpointId}|{persona}",
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC303,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = mutator.Endpoint.EndpointId,
                        LocationType = mutator.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = mutator.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Route-vs-Body ID mismatch BOLA ({persona}): '{mutator.Endpoint.EndpointId}' authorized route ID '{idB}' but modified {SecurityPersonaDescriptor.AuthorizedOwner}'s entity '{idA}' from request body (HTTP {mismatchResult.StatusCode}).",
                        Evidence = $"RouteId={idB}; BodyTargetId={idA}; {law1.Evidence}; {FormatStepChainEvidence(minimal)}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });

                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    persona,
                    mutator.Endpoint.EndpointId,
                    "Fail",
                    mismatchResult.StatusCode,
                    "RouteBodyIdMismatchConfirmedInDb",
                    $"ChainType=C8d; Endpoints={endpointsList}; StopStep=RouteBodyIdMismatchUpdate; RouteId={idB}; BodyId={idA}; ObservationSource={deltaA.ObservationSource}; Law=Law1; {law1.Evidence}");
            }
        }
    }

    // =========================================================================
    // C9: Stored Output-Encoding / Stored XSS Flow Chain Across APIs (R7)
    // =========================================================================
    private async Task ExecuteChainC9StoredOutputEncodingFlowAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("C9", "MaxFlowDepthTooLow");
            return;
        }

        // Prioritize families that expose HTML preview/render/export endpoints first, then other read-back families.
        List<ResourceFamilyGroup> candidateFamilies = flowGraph.Families.Values
            .Where(f => (f.Producers.Count > 0 || f.Mutators.Count > 0)
                && (f.Readers.Count > 0 || f.ConsumerExporters.Any(static c => string.Equals(c.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(f => f.ConsumerExporters.Any(IsHtmlRenderCandidate) || f.Readers.Any(IsHtmlRenderCandidate) ? 1 : 0)
            .ThenBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidateFamilies.Count == 0)
        {
            state.SetSkipReasonIfUnused("C9", "NoWriterReaderFamily");
            return;
        }

        List<(
            ResourceFamilyGroup Family,
            ClassifiedEndpointNode Writer,
            List<string> WritableStringFields,
            List<ClassifiedEndpointNode> ReadBackEndpoints)> validEntries = [];

        foreach (ResourceFamilyGroup family in candidateFamilies)
        {
            ClassifiedEndpointNode writer = family.Producers.Count > 0
                ? SelectPrimaryProducer(family)
                : family.Mutators[0];

            List<string> writableStringFields = GetWritableNonIdStringFieldNames(writer.Endpoint);
            if (writableStringFields.Count == 0)
            {
                continue;
            }

            List<ClassifiedEndpointNode> readBackEndpoints = [
                .. family.ConsumerExporters.Where(static c => string.Equals(c.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)),
                .. family.Readers.Where(static r => string.Equals(r.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            ];

            readBackEndpoints = readBackEndpoints
                .GroupBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .Select(static g => g.First())
                .OrderByDescending(static n => IsHtmlRenderCandidate(n) ? 1 : 0)
                .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (readBackEndpoints.Count == 0)
            {
                continue;
            }

            validEntries.Add((family, writer, writableStringFields, readBackEndpoints));
        }

        if (validEntries.Count == 0)
        {
            state.SetSkipReasonIfUnused("C9", "NoWriterReaderFamily");
            return;
        }

        void RecordBudgetExhaustedForRemaining(int startEntryIndex, int startReaderIndex)
        {
            for (int ei = startEntryIndex; ei < validEntries.Count; ei++)
            {
                var entry = validEntries[ei];
                int rStart = ei == startEntryIndex ? startReaderIndex : 0;
                for (int ri = rStart; ri < entry.ReadBackEndpoints.Count; ri++)
                {
                    ClassifiedEndpointNode remainingReader = entry.ReadBackEndpoints[ri];
                    state.RecordBudgetExhausted(
                        "C9",
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        remainingReader.Endpoint.EndpointId,
                        $"ChainType=C9; Endpoints=[{entry.Writer.Endpoint.EndpointId},{remainingReader.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                }
            }
        }

        for (int entryIndex = 0; entryIndex < validEntries.Count; entryIndex++)
        {
            (ResourceFamilyGroup family, ClassifiedEndpointNode writer, List<string> writableStringFields, List<ClassifiedEndpointNode> readBackEndpoints) =
                validEntries[entryIndex];

            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 2))
            {
                RecordBudgetExhaustedForRemaining(entryIndex, startReaderIndex: 0);
                return;
            }

            // Build a single write payload injecting distinct field-tagged HTML verification markers into each writable string field.
            (string writeBody, Dictionary<string, (string FieldName, string Tag, bool IsRichText)> injectedTags) =
                BuildStoredMarkupVerificationBodyJson(writer.Endpoint, writableStringFields, state, useUntaggedBaseline: false);

            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, writer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string? existingId = state.ValuePool.GetLatestOwnedId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            string writeUrl = MaterializeRoute(writer.Endpoint, existingId);

            StepExecutionResult writeResult = await SendStepAsync(
                    state,
                    writer.Endpoint,
                    writeUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    writeBody,
                    stepIndex: 0,
                    chainLabel: "StoreHtmlCanary",
                    cancellationToken)
                .ConfigureAwait(false);

            // Z4: When all-fields HTML canary creation is rejected by single-field validation (non-auth, non-transient 4xx)
            // and the DTO exposes >= 2 writable string fields, fall back to injecting the HTML canary into one field at a time
            // while keeping all other fields at valid untagged baseline values.
            if (!writeResult.IsSuccess
                && !writeResult.SkippedUnsupported
                && writeResult.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
                && !writeResult.IsTransientRejection
                && !FlowDataStateOracle.IsTransientRejectionStatus(writeResult.StatusCode)
                && writeResult.StatusCode < 500
                && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(writeResult.ResponseBody)
                && writableStringFields.Count >= 2)
            {
                List<string> orderedFallbackFields = writableStringFields
                    .OrderByDescending(static f => RichTextFieldKeywords.Any(k => f.Contains(k, StringComparison.OrdinalIgnoreCase)) ? 1 : 0)
                    .ToList();

                foreach (string candidateField in orderedFallbackFields)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 1))
                    {
                        break;
                    }

                    (string singleWriteBody, Dictionary<string, (string FieldName, string Tag, bool IsRichText)> singleInjectedTags) =
                        BuildStoredMarkupVerificationBodyJson(
                            writer.Endpoint,
                            [candidateField],
                            state,
                            useUntaggedBaseline: true);

                    StepExecutionResult singleWriteResult = await SendStepAsync(
                            state,
                            writer.Endpoint,
                            writeUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            singleWriteBody,
                            stepIndex: 0,
                            chainLabel: "StoreHtmlCanary",
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (singleWriteResult.IsSuccess)
                    {
                        writeResult = singleWriteResult;
                        writeBody = singleWriteBody;
                        injectedTags = singleInjectedTags;
                        break;
                    }

                    if (singleWriteResult.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
                        || singleWriteResult.IsTransientRejection
                        || FlowDataStateOracle.IsTransientRejectionStatus(singleWriteResult.StatusCode)
                        || singleWriteResult.StatusCode >= 500)
                    {
                        break;
                    }
                }
            }

            if (!writeResult.IsSuccess)
            {
                foreach (ClassifiedEndpointNode reader in readBackEndpoints)
                {
                    state.RecordChainAttempt("C9");
                    state.RecordChainOutcome(
                        "C9",
                        completed: false,
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        reader.Endpoint.EndpointId,
                        "NotEvaluated",
                        writeResult.StatusCode,
                        "StoreHtmlCanaryFailed",
                        $"ChainType=C9; Endpoints=[{writer.Endpoint.EndpointId},{reader.Endpoint.EndpointId}]; StopStep=StoreHtmlCanary; EntityId=none; ObservationSource=None");
                }

                continue;
            }

            string? createdId = await ResolveCreatedEntityIdAsync(
                    family,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    writeResult,
                    writeBody,
                    preKnownIds,
                    beforeTableKeys,
                    state,
                    cancellationToken)
                .ConfigureAwait(false) ?? existingId;

            for (int readerIndex = 0; readerIndex < readBackEndpoints.Count; readerIndex++)
            {
                ClassifiedEndpointNode reader = readBackEndpoints[readerIndex];
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 1))
                {
                    RecordBudgetExhaustedForRemaining(entryIndex, readerIndex);
                    return;
                }

                if (HasRoutePlaceholder(reader.Endpoint) && string.IsNullOrWhiteSpace(createdId))
                {
                    state.RecordChainAttempt("C9");
                    state.RecordChainOutcome(
                        "C9",
                        completed: false,
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        reader.Endpoint.EndpointId,
                        "NotEvaluated",
                        statusCode: 0,
                        "MissingCreatedEntityId",
                        $"ChainType=C9; Endpoints=[{writer.Endpoint.EndpointId},{reader.Endpoint.EndpointId}]; StopStep=ReadBackHtmlRender; EntityId=none; ObservationSource=None");
                    continue;
                }

                state.RecordChainAttempt("C9");
                string readUrl = MaterializeRoute(reader.Endpoint, createdId);
                StepExecutionResult readResult = await SendStepAsync(
                        state,
                        reader.Endpoint,
                        readUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        jsonBody: null,
                        stepIndex: 1,
                        chainLabel: "ReadBackHtmlRender",
                        cancellationToken)
                    .ConfigureAwait(false);

                string endpointsList = $"[{writer.Endpoint.EndpointId},{reader.Endpoint.EndpointId}]";
                string mediaType = readResult.ContentType ?? "unknown";

                if (!readResult.IsSuccess)
                {
                    state.RecordChainOutcome(
                        "C9",
                        completed: true,
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        reader.Endpoint.EndpointId,
                        "NotEvaluated",
                        readResult.StatusCode,
                        "ReadBackRejected",
                        $"ChainType=C9; Endpoints={endpointsList}; StopStep=ReadBackHtmlRender; EntityId={createdId ?? "none"}; ContentType={mediaType}");
                    continue;
                }

                bool isHtmlResponse = IsHtmlOrSvgMediaType(mediaType);
                (string? matchedField, string? matchedPattern) = FindUnescapedDangerousMarkup(readResult.ResponseBody, injectedTags);

                if (isHtmlResponse)
                {
                    if (matchedField is not null)
                    {
                        List<SecurityFlowStepRecord> steps = [writeResult.Record, readResult.Record];
                        IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                                steps,
                                requiredLabels: ["StoreHtmlCanary", "ReadBackHtmlRender"],
                                cancellationToken)
                            .ConfigureAwait(false);

                        string chainName = $"C9:StoredXss:{family.ResourceFamily}:{writer.Endpoint.EndpointId}->{reader.Endpoint.EndpointId}:{matchedField}";
                        state.Transcripts.Add(new SecurityFlowTranscript
                        {
                            Seed = state.Seed,
                            ChainName = chainName,
                            RuleId = MSecurityRuleIds.MSEC308,
                            EndpointId = reader.Endpoint.EndpointId,
                            OriginalSteps = steps,
                            MinimalShrunkSteps = minimal
                        });

                        state.AddFindingIfUnique(
                            dedupKey: $"C9|{writer.Endpoint.EndpointId}|{reader.Endpoint.EndpointId}|{matchedField}",
                            new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC308,
                                Severity = MSecuritySeverity.High,
                                OwaspApiCategory = "API8:2023",
                                OwaspTop10Category = "A03:2025",
                                CweId = "CWE-79",
                                EndpointId = reader.Endpoint.EndpointId,
                                LocationType = reader.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                                LocationMember = reader.Endpoint.Transport.ActionMethodName ?? Name,
                                Message = $"Stored HTML/XSS output-encoding vulnerability: markup stored via '{writer.Endpoint.EndpointId}' (field '{matchedField}') was rendered unescaped in '{reader.Endpoint.EndpointId}' ({mediaType}).",
                                Evidence = $"StoredAt={writer.Endpoint.EndpointId}; Field={matchedField}; RenderedAt={reader.Endpoint.EndpointId}; ContentType={mediaType}; UnescapedMarker={matchedPattern}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}; {FormatStepChainEvidence(minimal)}",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });

                        state.RecordChainOutcome(
                            "C9",
                            completed: true,
                            MSecurityRuleIds.MSEC308,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            reader.Endpoint.EndpointId,
                            "Fail",
                            readResult.StatusCode,
                            "UnescapedMarkupRenderedInHtml",
                            $"ChainType=C9; Endpoints={endpointsList}; StopStep=ReadBackHtmlRender; EntityId={createdId ?? "none"}; ContentType={mediaType}; Field={matchedField}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    }
                    else
                    {
                        state.RecordChainOutcome(
                            "C9",
                            completed: true,
                            MSecurityRuleIds.MSEC308,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            reader.Endpoint.EndpointId,
                            "Pass",
                            readResult.StatusCode,
                            "HtmlOutputEncodedOrSanitized",
                            $"ChainType=C9; Endpoints={endpointsList}; StopStep=ReadBackHtmlRender; EntityId={createdId ?? "none"}; ContentType={mediaType}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    }
                }
                else
                {
                    // Non-HTML JSON API: never classify JSON verbatim storage as confirmed XSS; record explicit ledger guidance.
                    string reason = matchedField is not null
                        ? "JsonVerbatimRequiresFrontendCheck"
                        : "StoredMarkupNotEchoedInJson";
                    state.RecordChainOutcome(
                        "C9",
                        completed: true,
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        reader.Endpoint.EndpointId,
                        "Pass",
                        readResult.StatusCode,
                        reason,
                        $"ChainType=C9; Endpoints={endpointsList}; StopStep=ReadBackHtmlRender; EntityId={createdId ?? "none"}; ContentType={mediaType}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}; Note=JSON API response — requires frontend output-encoding check (not confirmed XSS)");
                }
            }
        }
    }

    private static HashSet<string> BuildVictimStringExclusionSet(
        IReadOnlySet<string>? attackerKnownFieldValues,
        IReadOnlySet<string>? attackerKnownEntityIds,
        string? attackerTenantId,
        string? attackerUserId,
        string? targetEntityId)
    {
        HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase);
        if (attackerKnownFieldValues is { Count: > 0 })
        {
            foreach (string value in attackerKnownFieldValues)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    excluded.Add(value.Trim());
                }
            }
        }

        if (attackerKnownEntityIds is { Count: > 0 })
        {
            foreach (string id in attackerKnownEntityIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    excluded.Add(id.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(attackerTenantId))
        {
            excluded.Add(attackerTenantId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(attackerUserId))
        {
            excluded.Add(attackerUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            excluded.Add(targetEntityId.Trim());
        }

        return excluded;
    }

    private sealed record WalkAuthEvaluation(
        int StepIndex,
        string EndpointId,
        SecurityPersonaDescriptor Persona,
        int StatusCode,
        string EntityId,
        FlowLawEvaluationResult Eval);

    private static int GetLawVerdictRank(string? verdict)
    {
        if (string.Equals(verdict, "ConfirmedFail", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (string.Equals(verdict, "SuspectedFail", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (string.Equals(verdict, "Pass", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return 1;
    }

    // =========================================================================
    // Tier A: Causal Lifecycle Exploration + Adaptive Random Walk (R5 + R12)
    // =========================================================================
    private async Task ExecuteTierAAdaptiveRandomWalkAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        MuonroiSecurityTestOptions effectiveOptions,
        CancellationToken cancellationToken)
    {
        int maxWalkChains = effectiveOptions.MaxAdaptiveWalkChains;
        if (flowGraph.Nodes.Count == 0 || state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("TierA_RandomWalk", "InsufficientGraphOrDepth");
            return;
        }

        // Phase 1: Deterministic 3-step causal lifecycle exploration (Create -> Transition -> Cross-Persona Read/Download/Mutate)
        // plus R12 runtime edge discovery. Catches multi-step staged-resource leaks (e.g. Create -> Stage -> Download).
        if (flowGraph.Nodes.Count >= 2)
        {
            await ExecuteTierACausalLifecycleWalksAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        }

        // Phase 1b (Z5): Deterministic cross-tenant collection list read step (1 collection reader per family).
        await ExecuteDeterministicCrossTenantCollectionReadsAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        if (flowGraph.Nodes.Count < 2)
        {
            state.SetSkipReasonIfUnused("TierA_RandomWalk", "InsufficientGraphOrDepth");
            return;
        }

        DatabaseStateResetter? dbResetter = effectiveOptions.EnablePerFlowDatabaseReset
            ? new DatabaseStateResetter(effectiveOptions, state.Logger)
            : null;
        if (dbResetter is not null)
        {
            await dbResetter.PrepareSnapshotsAsync(state.Context.HostContext.Services, cancellationToken).ConfigureAwait(false);
        }

        int checkpointInterval = Math.Max(1, effectiveOptions.SimulationCheckpointIntervalChains);

        string environmentName = state.Context.HostContext.Services.GetService<IHostEnvironment>()?.EnvironmentName
            ?? state.Context.Graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(
            state.Context.AuthAdapter,
            state.Context.Profile);
        bool supportsCrossTenant = SupportsCrossTenantAttacker(state);

        List<ClassifiedEndpointNode> orderedNodes = flowGraph.Nodes
            .OrderBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Include write/mutating, privilege, AND parameterless POST ConsumerExporters (e.g. POST /exports/sessions).
        List<ClassifiedEndpointNode> entryNodes = orderedNodes
            .Where(static n => n.Archetype is SecurityEndpointArchetype.Producer
                or SecurityEndpointArchetype.Mutator
                or SecurityEndpointArchetype.PrivilegeSession
                or SecurityEndpointArchetype.Reader
                || (string.Equals(n.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(n.Endpoint)))
            .OrderByDescending(static n => n.Archetype is SecurityEndpointArchetype.Producer or SecurityEndpointArchetype.Mutator or SecurityEndpointArchetype.PrivilegeSession ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (entryNodes.Count == 0)
        {
            entryNodes = orderedNodes;
        }

        ulong prng = state.Seed ^ 0x9E3779B97F4A7C15UL;
        int cappedChains = Math.Clamp(maxWalkChains, 1, 5000);
        HashSet<string> endpointsFailedRandomGuid = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ClassifiedEndpointNode> producerByFamily = [];
        foreach (ClassifiedEndpointNode node in orderedNodes)
        {
            if ((node.Archetype == SecurityEndpointArchetype.Producer
                    || (string.Equals(node.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) && !HasRoutePlaceholder(node.Endpoint)))
                && !producerByFamily.ContainsKey(node.ResourceFamily))
            {
                producerByFamily[node.ResourceFamily] = node;
            }
        }

        for (int walkIndex = 0; walkIndex < cappedChains; walkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ShouldHaltForMemoryWatchdog(effectiveOptions.MaxSimulationWorkingSetMb, state))
            {
                state.HaltedByMemoryWatchdog = true;
                return;
            }

            if (dbResetter is not null && walkIndex > 0)
            {
                _ = await dbResetter.ResetAsync(state.Context.HostContext.Services, cancellationToken).ConfigureAwait(false);
            }

            int chainLength = 2 + (int)(NextRandom(ref prng) % (ulong)Math.Max(1, state.MaxFlowDepth - 1));
            if (!state.HasBudget(chainLength))
            {
                state.RecordBudgetExhausted(
                    "TierA_RandomWalk",
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    entryNodes[0].Endpoint.EndpointId,
                    $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StopStep=BudgetCheck");
                return;
            }

            state.RecordChainAttempt("TierA_RandomWalk");
            List<SecurityFlowStepRecord> steps = [];
            List<(ClassifiedEndpointNode Node, string Url, SecurityPersonaDescriptor Persona, string? Body, StepExecutionResult Result)> replayPlan = [];
            List<WalkAuthEvaluation> walkAuthEvals = [];
            List<(int StepIndex, string EndpointId, SecurityPersonaDescriptor Persona, int StatusCode)> unevaluatedUnauthorizedSuccesses = [];

            ClassifiedEndpointNode current = entryNodes[(int)(NextRandom(ref prng) % (ulong)entryNodes.Count)];
            bool chainFailed = false;
            string failureReason = string.Empty;
            string failureEndpointId = current.Endpoint.EndpointId;
            string? failureProbeId = null;
            string? failureResponseBody = null;
            bool failureLeakedStackTrace = false;
            bool failureEndpointIsAnonymous = false;
            bool chainFoundAuthViolation = false;
            StepExecutionResult? lastStepResult = null;
            ClassifiedEndpointNode? lastStepNode = null;
            string? lastStepUrl = null;
            string? lastStepBody = null;

            for (int stepIdx = 0; stepIdx < chainLength; stepIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(1))
                {
                    break;
                }

                // Skip known or declared revoke/logout endpoints in random walks so we don't prematurely revoke the owner token before C5.
                if (IsRevokeOrLogoutEndpoint(current) || IsDeclaredRevocationEndpoint(current, state))
                {
                    current = PickNextCausalNode(flowGraph, orderedNodes, current, ref prng);
                    if (IsRevokeOrLogoutEndpoint(current) || IsDeclaredRevocationEndpoint(current, state))
                    {
                        break;
                    }
                }

                string? ownerPooledId = state.ValuePool.GetLatestOwnedId(current.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                bool usedPooledId = !string.IsNullOrWhiteSpace(ownerPooledId) && HasRoutePlaceholder(current.Endpoint);
                string url = MaterializeRoute(current.Endpoint, ownerPooledId);

                SecurityPersonaDescriptor persona = stepIdx == 0
                    ? SecurityPersonaDescriptor.AuthorizedOwner
                    : PickWalkPersona(ref prng, current, unauthorizedPersonas);

                string? body = BuildWalkRequestBody(state.Logger, current.Endpoint, ownerPooledId, branchSeeds, ref prng, state, persona);

                // Capture pre-step DB snapshot when an unauthorized persona targets Owner A's known resource.
                bool isUnauthorizedStep = persona != SecurityPersonaDescriptor.AuthorizedOwner
                    && !current.Endpoint.EndpointAuth.HasAllowAnonymous
                    && !current.Endpoint.EndpointAuth.HasPublicEndpointAttribute;

                FlowEntityRowSnapshot? beforeAuthSnapshot = isUnauthorizedStep && !string.IsNullOrWhiteSpace(ownerPooledId)
                    ? await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            ownerPooledId,
                            current.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: null,
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false)
                    : null;

                StepExecutionResult stepResult = await SendStepAsync(
                        state,
                        current.Endpoint,
                        url,
                        persona,
                        body,
                        stepIdx,
                        chainLabel: $"TierA-Walk{walkIndex + 1}-Step{stepIdx + 1}",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (stepResult.StatusCode == 401
                    && persona == SecurityPersonaDescriptor.AuthorizedOwner
                    && state.Context.AuthAdapter is not null)
                {
                    _ = await state.Context.AuthAdapter
                        .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                }

                bool stepTriggeredOutboundBlock = stepResult.TriggeredOutboundBlock;
                bool stepHitVirtualGrpc = stepResult.HitVirtualGrpc;

                steps.Add(stepResult.Record);
                replayPlan.Add((current, url, persona, body, stepResult));
                lastStepResult = stepResult;
                lastStepNode = current;
                lastStepUrl = url;
                lastStepBody = body;

                // R12 runtime edge discovery: if endpoint previously failed 404/NOT_FOUND with a synthetic GUID
                // and now succeeded using a pooled ID from a producer, record a Runtime edge!
                if (!usedPooledId && HasRoutePlaceholder(current.Endpoint)
                    && (stepResult.StatusCode == StatusCodes.Status404NotFound
                        || FlowDataStateOracle.ContainsEntityNotFoundMarker(stepResult.ResponseBody)))
                {
                    endpointsFailedRandomGuid.Add(current.Endpoint.EndpointId);
                }
                else if (usedPooledId && stepResult.IsSuccess
                    && endpointsFailedRandomGuid.Contains(current.Endpoint.EndpointId)
                    && producerByFamily.TryGetValue(current.ResourceFamily, out ClassifiedEndpointNode? familyProducer)
                    && !ReferenceEquals(familyProducer, current))
                {
                    string routeParam = ExtractFirstRouteParamName(current.Endpoint) ?? "id";
                    _ = flowGraph.RecordRuntimeEdge(familyProducer, "id", current, routeParam, "Route");
                }

                if (stepResult.IsSuccess && !string.IsNullOrWhiteSpace(stepResult.ResponseBody))
                {
                    bool isWalkTopLevelCreate = string.Equals(stepResult.Record.Method, "POST", StringComparison.OrdinalIgnoreCase)
                        && !HasRoutePlaceholder(current.Endpoint);
                    string? walkExtractedId = ExtractResourceId(
                        state.ValuePool,
                        current.ResourceFamily,
                        persona,
                        stepResult,
                        isCreatedOrSeeded: isWalkTopLevelCreate);

                    // W1: Record entity IDs and field values created by this persona on top-level POST creates
                    // (never pollute attacker-owned sets with leaked GET responses targeting victim entities).
                    if (isWalkTopLevelCreate
                        && (string.IsNullOrWhiteSpace(ownerPooledId)
                            || string.IsNullOrWhiteSpace(walkExtractedId)
                            || !string.Equals(walkExtractedId, ownerPooledId, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (persona == SecurityPersonaDescriptor.AuthorizedOwner && !string.IsNullOrWhiteSpace(walkExtractedId))
                        {
                            ProducerTagMode walkTagMode = state.GetProducerTagMode(current.Endpoint.EndpointId);
                            if (walkTagMode == ProducerTagMode.Untagged)
                            {
                                state.MarkEntityCreatedWithoutUniqueTag(walkExtractedId);
                            }
                            else
                            {
                                state.RecordVictimExclusiveFieldValuesFromBody(walkExtractedId, body);
                            }

                            ResourceFamilyGroup? walkFamily = flowGraph.Families.TryGetValue(current.ResourceFamily, out ResourceFamilyGroup? wf) ? wf : null;
                            await EnsureOwnerCreatedBaselineCachedAsync(
                                    state,
                                    current.ResourceFamily,
                                    walkFamily,
                                    walkExtractedId,
                                    stepResult,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }

                        state.RecordPersonaOwnEntityValues(persona, walkExtractedId, body, stepResult.ResponseBody);
                    }
                }

                // R5: Evaluate 4-Law Authorization Oracle on every unauthorized step.
                if (isUnauthorizedStep && stepResult.IsSuccess
                    && ShouldEnforceUnauthorizedAccess(state, current.Endpoint, persona, supportsCrossTenant))
                {
                    // Law 3: Previously baseline-403 endpoint became allowed.
                    if (state.WasBaseline403(persona, current.Endpoint.EndpointId)
                        && ResponseContainsNonEmptyDomainPayload(stepResult.ResponseBody))
                    {
                        chainFoundAuthViolation = true;
                        IReadOnlyList<SecurityFlowStepRecord> minimal = steps.Count > 2
                            ? await ShrinkCausalTranscriptAsync(steps, [steps[^1].ChainLabel ?? string.Empty], cancellationToken).ConfigureAwait(false)
                            : steps;
                        state.AddFindingIfUnique(
                            dedupKey: $"TierA|Law3|{current.Endpoint.EndpointId}|{persona}",
                            new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC303,
                                Severity = MSecuritySeverity.High,
                                OwaspApiCategory = "API5:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-269",
                                EndpointId = current.Endpoint.EndpointId,
                                LocationType = nameof(CombinatorialFlowMatrixRunner),
                                LocationMember = "TierA_AdaptiveRandomWalk",
                                Message = $"Adaptive walk Law 3 violation ({persona}): endpoint '{current.Endpoint.EndpointId}' returned HTTP 403 at baseline but succeeded with HTTP {stepResult.StatusCode} during multi-step flow.",
                                Evidence = $"Law=Law3; Seed=0x{state.Seed:X16}; {FormatStepChainEvidence(minimal)}",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });
                        state.Transcripts.Add(new SecurityFlowTranscript
                        {
                            Seed = state.Seed,
                            ChainName = $"TierA:Law3:{walkIndex + 1}:{current.Endpoint.EndpointId}",
                            RuleId = MSecurityRuleIds.MSEC303,
                            EndpointId = current.Endpoint.EndpointId,
                            OriginalSteps = steps,
                            MinimalShrunkSteps = minimal
                        });
                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            current.Endpoint.EndpointId,
                            "Fail",
                            stepResult.StatusCode,
                            "AdaptiveWalkLaw3Escalation",
                            $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StopStep=Step{stepIdx + 1}; Law=Law3");
                        break;
                    }

                    // Law 2 (GET disclosure) or Law 1 (Write mutation) on Owner A's entity ID.
                    if (!string.IsNullOrWhiteSpace(ownerPooledId) && beforeAuthSnapshot is { Found: true })
                    {
                        bool isRead = string.Equals(current.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                        FlowLawEvaluationResult authEval;

                        if (isRead)
                        {
                            (string? attackerTenantId, string? attackerUserId) = state.GetPersonaIdentity(persona);
                            (string? victimTenantId, string? victimUserId) = state.GetVictimIdentity();
                            ResourceFamilyGroup? currentFamily = flowGraph.Families.TryGetValue(current.ResourceFamily, out ResourceFamilyGroup? cf) ? cf : null;
                            bool isIdScopedRead = IsIdScopedReadRequest(current.Endpoint, stepResult.Record.RequestUri, ownerPooledId);
                            IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null;
                            if (stepResult.IsSuccess)
                            {
                                returnedElementSnapshots = await FlowDataStateOracle
                                    .CaptureReturnedCollectionElementSnapshotsAsync(
                                        state.Context.HostContext.Services,
                                        stepResult.ResponseBody,
                                        current.ResourceFamily,
                                        ownerSnapshot: beforeAuthSnapshot,
                                        targetEntityId: ownerPooledId,
                                        logger: state.Logger,
                                        cancellationToken: cancellationToken,
                                        observedSqlTables: state.MergeObservedTables(currentFamily, stepResult),
                                        explicitTableMappings: state.ResourceTableMappings)
                                    .ConfigureAwait(false);
                            }

                            string? walkAttackerBaselineId = null;
                            FlowEntityRowSnapshot? walkAttackerBaselineSnapshot = null;
                            if (!isIdScopedRead)
                            {
                                (walkAttackerBaselineId, walkAttackerBaselineSnapshot) =
                                    await TryResolveCachedOrPooledAttackerBaselineAsync(
                                            state,
                                            current.ResourceFamily,
                                            currentFamily,
                                            persona,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                            }

                            state.TryGetOwnerCreatedBaselineRow(
                                current.ResourceFamily,
                                out _,
                                out FlowEntityRowSnapshot? walkOwnerCreatedBaseline);
                            IReadOnlyList<VictimTenantStringMatch>? walkVictimStringMatches = null;
                            if (!isIdScopedRead && stepResult.IsSuccess && beforeAuthSnapshot is { Found: true })
                            {
                                (string? walkVictimStoredTenant, string? walkAttackerStoredTenant) = FlowDataStateOracle
                                    .ResolveStoredTenantsForComparison(
                                        beforeAuthSnapshot,
                                        walkOwnerCreatedBaseline,
                                        walkAttackerBaselineSnapshot,
                                        victimTenantId,
                                        victimUserId,
                                        attackerTenantId,
                                        attackerUserId);
                                if (!string.IsNullOrWhiteSpace(walkVictimStoredTenant))
                                {
                                    HashSet<string> walkExcludedValues = BuildVictimStringExclusionSet(
                                        state.GetPersonaKnownFieldValues(persona),
                                        state.GetPersonaKnownEntityIds(persona),
                                        attackerTenantId,
                                        attackerUserId,
                                        ownerPooledId);
                                    walkVictimStringMatches = await FlowDataStateOracle
                                        .FindVictimTenantExclusiveStringMatchesAsync(
                                            state.Context.HostContext.Services,
                                            beforeAuthSnapshot,
                                            walkVictimStoredTenant,
                                            walkAttackerStoredTenant,
                                            stepResult.ResponseBody,
                                            excludedValues: walkExcludedValues,
                                            logger: state.Logger,
                                            cancellationToken: cancellationToken)
                                        .ConfigureAwait(false);
                                }
                            }

                            authEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                                attackSucceeded: true,
                                stepResult.ResponseBody,
                                beforeAuthSnapshot,
                                ownerPooledId,
                                requestQueryOrRouteEcho: ownerPooledId,
                                attackerKnownFieldValues: state.GetPersonaKnownFieldValues(persona),
                                attackerKnownEntityIds: state.GetPersonaKnownEntityIds(persona),
                                attackerTenantId: attackerTenantId,
                                attackerUserId: attackerUserId,
                                victimTenantId: victimTenantId,
                                victimUserId: victimUserId,
                                isIdScopedRead: isIdScopedRead,
                                restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(ownerPooledId),
                                victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(ownerPooledId),
                                returnedElementSnapshots: returnedElementSnapshots,
                                isDeclaredSharedTenantResource: currentFamily is not null && state.IsDeclaredSharedTenantResource(currentFamily),
                                attackerBaselineSnapshot: walkAttackerBaselineSnapshot,
                                attackerBaselineEntityId: walkAttackerBaselineId,
                                requireAttackerBaselineForCollectionPass: !isIdScopedRead,
                                ownerCreatedBaselineSnapshot: walkOwnerCreatedBaseline,
                                victimTenantStringMatches: walkVictimStringMatches);
                        }
                        else
                        {
                            FlowEntityRowSnapshot afterAuthSnapshot = await FlowDataStateOracle
                                .CaptureEntityRowSnapshotAsync(
                                    state.Context.HostContext.Services,
                                    ownerPooledId,
                                    current.ResourceFamily,
                                    state.Logger,
                                    cancellationToken,
                                    observedSqlTables: ExtractObservedSqlTables(stepResult.PeerCalls),
                                    explicitTableMappings: state.ResourceTableMappings)
                                .ConfigureAwait(false);
                            FlowDataDelta authDelta = FlowDataStateOracle.CompareSnapshots(
                                beforeAuthSnapshot,
                                afterAuthSnapshot,
                                stepResult.PeerCalls,
                                ownerPooledId);
                            authEval = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                                attackSucceeded: true,
                                authDelta,
                                readBackConfirmedMutation: false,
                                targetEntityId: ownerPooledId);
                        }

                        walkAuthEvals.Add(new WalkAuthEvaluation(
                            stepIdx,
                            current.Endpoint.EndpointId,
                            persona,
                            stepResult.StatusCode,
                            ownerPooledId,
                            authEval));

                        if (authEval.Verdict is "ConfirmedFail" or "SuspectedFail")
                        {
                            chainFoundAuthViolation = true;
                            IReadOnlyList<SecurityFlowStepRecord> minimal = steps.Count > 2
                                ? await ShrinkCausalTranscriptAsync(steps, [steps[^1].ChainLabel ?? string.Empty], cancellationToken).ConfigureAwait(false)
                                : steps;
                            state.AddFindingIfUnique(
                                dedupKey: $"TierA|{authEval.LawId}|{current.Endpoint.EndpointId}|{persona}",
                                new MSecurityFinding
                                {
                                    RuleId = MSecurityRuleIds.MSEC303,
                                    Severity = authEval.RecommendedSeverity,
                                    OwaspApiCategory = "API1:2023",
                                    OwaspTop10Category = "A01:2025",
                                    CweId = "CWE-639",
                                    EndpointId = current.Endpoint.EndpointId,
                                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                                    LocationMember = "TierA_AdaptiveRandomWalk",
                                    Message = $"Adaptive walk {authEval.LawId} violation ({persona}): unauthorized access/mutation of '{current.ResourceFamily}' (id={ownerPooledId}) via '{current.Endpoint.EndpointId}' (HTTP {stepResult.StatusCode}).",
                                    Evidence = $"{authEval.Evidence}; Seed=0x{state.Seed:X16}; {FormatStepChainEvidence(minimal)}",
                                    IsRuntimeFinding = true,
                                    IsSuppressedByBaseline = false
                                });
                            state.Transcripts.Add(new SecurityFlowTranscript
                            {
                                Seed = state.Seed,
                                ChainName = $"TierA:{authEval.LawId}:{walkIndex + 1}:{current.Endpoint.EndpointId}",
                                RuleId = MSecurityRuleIds.MSEC303,
                                EndpointId = current.Endpoint.EndpointId,
                                OriginalSteps = steps,
                                MinimalShrunkSteps = minimal
                            });
                            state.RecordChainOutcome(
                                "TierA_RandomWalk",
                                completed: true,
                                MSecurityRuleIds.MSEC303,
                                persona,
                                current.Endpoint.EndpointId,
                                "Fail",
                                stepResult.StatusCode,
                                authEval.Reason,
                                $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StopStep=Step{stepIdx + 1}; EntityId={ownerPooledId}; Law={authEval.LawId}; {authEval.Evidence}");
                            break;
                        }
                    }
                    else
                    {
                        unevaluatedUnauthorizedSuccesses.Add((stepIdx, current.Endpoint.EndpointId, persona, stepResult.StatusCode));
                    }
                }

                bool isUnhandled5xx = stepResult.StatusCode >= 500
                    && !stepResult.IsTransientRejection
                    && !FlowDataStateOracle.IsTransientRejectionStatus(stepResult.StatusCode);
                bool leaksStackTrace = !isDevelopment
                    && !string.IsNullOrWhiteSpace(stepResult.ResponseBody)
                    && (stepResult.ResponseBody.Contains("   at ", StringComparison.Ordinal)
                        || stepResult.ResponseBody.Contains("StackTrace", StringComparison.Ordinal));

                bool isHealthEndpoint503 = stepResult.StatusCode == StatusCodes.Status503ServiceUnavailable
                    && IsInfrastructureHealthRoute(current.Endpoint.Transport.RouteTemplate);
                if ((isUnhandled5xx && !stepTriggeredOutboundBlock && !isHealthEndpoint503) || leaksStackTrace)
                {
                    if (TryClassifyNonSecurityWalkFailure(state, current, stepResult, leaksStackTrace))
                    {
                        break;
                    }

                    chainFailed = true;
                    failureEndpointId = current.Endpoint.EndpointId;
                    failureProbeId = stepResult.ProbeId;
                    failureResponseBody = stepResult.ResponseBody;
                    failureLeakedStackTrace = leaksStackTrace;
                    failureEndpointIsAnonymous = current.Endpoint.EndpointAuth.HasAllowAnonymous;
                    failureReason = isUnhandled5xx
                        ? $"Adaptive walk triggered unhandled HTTP {stepResult.StatusCode} at step {stepIdx + 1} ({current.Endpoint.EndpointId})"
                        : $"Adaptive walk exposed raw stack trace at step {stepIdx + 1} ({current.Endpoint.EndpointId})";
                    break;
                }

                current = PickNextCausalNode(flowGraph, orderedNodes, current, ref prng);
            }

            if (chainFailed && steps.Count > 0)
            {
                Dictionary<int, MApiSecurityEndpointNode> endpointByStepIndex = [];
                for (int i = 0; i < replayPlan.Count; i++)
                {
                    endpointByStepIndex[steps[i].StepIndex] = replayPlan[i].Node.Endpoint;
                }

                int originalFailingStepIndex = steps[^1].StepIndex;
                IReadOnlyList<SecurityFlowStepRecord> minimalSteps = steps.Count > 2
                    ? await _shrinker.ShrinkAsync(
                            steps,
                            async (candidate, ct) => await ReplayWalkForFailureAsync(
                                    state,
                                    candidate,
                                    endpointByStepIndex,
                                    originalFailingStepIndex,
                                    isDevelopment,
                                    ct)
                                .ConfigureAwait(false),
                            cancellationToken)
                        .ConfigureAwait(false)
                    : steps;

                string dedupKey = $"TierA|{failureEndpointId}|{minimalSteps[^1].StatusCode}";
                string? probeDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, failureProbeId);
                string probeMeta = string.IsNullOrWhiteSpace(failureProbeId) ? string.Empty : $"ProbeId={failureProbeId}; ";
                string exceptionMeta = string.IsNullOrWhiteSpace(probeDiagnostics) ? string.Empty : $"; {probeDiagnostics}";
                bool isDownstreamMethodUnimplemented = !failureLeakedStackTrace
                    && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(probeDiagnostics, failureResponseBody);
                string causeMeta = isDownstreamMethodUnimplemented ? "Cause=DownstreamMethodUnimplemented; " : string.Empty;
                MSecuritySeverity replaySeverity = isDownstreamMethodUnimplemented
                    ? MSecuritySeverity.Medium
                    : (failureLeakedStackTrace || failureEndpointIsAnonymous)
                        ? MSecuritySeverity.High
                        : MSecuritySeverity.Medium;
                string replayMessage = isDownstreamMethodUnimplemented
                    ? $"{failureEndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP {minimalSteps[^1].StatusCode} instead of 501/503."
                    : $"{failureEndpointId}: {failureReason} (reproduced in {minimalSteps.Count} minimal step(s) from seed 0x{state.Seed:X16}).";
                state.AddFindingIfUnique(dedupKey, new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = replaySeverity,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = failureLeakedStackTrace ? "CWE-209" : "CWE-755",
                    EndpointId = failureEndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = replayMessage,
                    Evidence = $"{probeMeta}{causeMeta}Seed=0x{state.Seed:X16}; OriginalSteps={steps.Count}; ShrunkSteps={minimalSteps.Count}; Chain={FormatStepChainEvidence(minimalSteps)}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

                state.Transcripts.Add(new SecurityFlowTranscript
                {
                    Seed = state.Seed,
                    ChainName = $"TierA:AdaptiveWalk:{walkIndex + 1}:{failureEndpointId}",
                    RuleId = MSecurityRuleIds.MSEC303,
                    EndpointId = failureEndpointId,
                    OriginalSteps = steps,
                    MinimalShrunkSteps = minimalSteps
                });

                state.RecordChainOutcome(
                    "TierA_RandomWalk",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    steps[^1].Persona,
                    failureEndpointId,
                    "Fail",
                    minimalSteps[^1].StatusCode,
                    "AdaptiveWalkCrashOrStackLeak",
                    $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; ShrunkSteps={minimalSteps.Count}");
            }
            else if (!chainFoundAuthViolation && steps.Count > 0)
            {
                // Z1: Never discard Law 1 / Law 2 verdicts (e.g., NotEvaluated: VictimPresenceUnprovable,
                // OwnershipAmbiguous, NoVictimEvidenceInResponse) into a trailing Pass; AdaptiveWalkNoViolation.
                if (walkAuthEvals.Count > 0)
                {
                    List<WalkAuthEvaluation> collapsedEvals = walkAuthEvals
                        .GroupBy(static e => (e.EndpointId.ToUpperInvariant(), e.Persona))
                        .Select(static g => g
                            .OrderByDescending(static e => GetLawVerdictRank(e.Eval.Verdict))
                            .ThenBy(static e => e.StepIndex)
                            .First())
                        .OrderBy(static e => e.StepIndex)
                        .ToList();

                    for (int evalIdx = 0; evalIdx < collapsedEvals.Count; evalIdx++)
                    {
                        WalkAuthEvaluation walkEval = collapsedEvals[evalIdx];
                        if (evalIdx > 0)
                        {
                            state.RecordChainAttempt("TierA_RandomWalk");
                        }

                        string evalOutcome = string.Equals(walkEval.Eval.Verdict, "Pass", StringComparison.OrdinalIgnoreCase)
                            ? "Pass"
                            : "NotEvaluated";
                        string evalReason = walkEval.Eval.Reason;
                        string evalDetails =
                            $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StepIndex={walkEval.StepIndex + 1}; StepsExecuted={steps.Count}; EntityId={walkEval.EntityId}; Law={walkEval.Eval.LawId}; {walkEval.Eval.Evidence}";

                        if (IsAttackerPersona(walkEval.Persona) && !state.IsPersonaOperational(walkEval.Persona))
                        {
                            evalOutcome = "NotEvaluated";
                            evalReason = "AttackerPersonaNotOperational";
                            evalDetails = $"{evalDetails}; {state.FormatPersonaOperationalDiagnostics(walkEval.Persona)}";
                        }

                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: steps.Count >= chainLength,
                            MSecurityRuleIds.MSEC303,
                            walkEval.Persona,
                            walkEval.EndpointId,
                            evalOutcome,
                            walkEval.StatusCode,
                            evalReason,
                            evalDetails);
                    }
                }
                else if (unevaluatedUnauthorizedSuccesses.Count > 0)
                {
                    var distinctUnevaluated = unevaluatedUnauthorizedSuccesses
                        .GroupBy(static s => (s.EndpointId.ToUpperInvariant(), s.Persona))
                        .Select(static g => g.OrderBy(static s => s.StepIndex).First())
                        .OrderBy(static s => s.StepIndex)
                        .ToList();

                    for (int idx = 0; idx < distinctUnevaluated.Count; idx++)
                    {
                        (int uStepIdx, string uEndpointId, SecurityPersonaDescriptor uPersona, int uStatusCode) = distinctUnevaluated[idx];
                        if (idx > 0)
                        {
                            state.RecordChainAttempt("TierA_RandomWalk");
                        }

                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: steps.Count >= chainLength,
                            MSecurityRuleIds.MSEC303,
                            uPersona,
                            uEndpointId,
                            "NotEvaluated",
                            uStatusCode,
                            "OwnerSnapshotUnavailableForAuthCheck",
                            $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StepIndex={uStepIdx + 1}; StepsExecuted={steps.Count}; ObservationSource=Unobservable");
                    }
                }
                else
                {
                    string walkOutcome = "Pass";
                    string walkReason = "AdaptiveWalkNoViolation";
                    string walkDetails = $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StepsExecuted={steps.Count}";

                    SecurityFlowStepRecord? brokenAttackerStep = steps.FirstOrDefault(
                        s => IsAttackerPersona(s.Persona) && !state.IsPersonaOperational(s.Persona));
                    if (brokenAttackerStep is not null)
                    {
                        walkOutcome = "NotEvaluated";
                        walkReason = "AttackerPersonaNotOperational";
                        walkDetails = $"{walkDetails}; {state.FormatPersonaOperationalDiagnostics(brokenAttackerStep.Persona)}";
                    }
                    else
                    {
                        bool lastStepIsHttpStatusAuth = lastStepResult is not null
                            && lastStepResult.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden;
                        if (lastStepResult is not null
                            && lastStepNode is not null
                            && !lastStepResult.IsSuccess
                            && !lastStepIsHttpStatusAuth)
                        {
                            // W1 + X1: Never record Pass when the walk's final step failed for non-401/403 reasons without owner control succeeding.
                            string rejReason = ExtractRejectionReason(lastStepResult);
                            bool ownerControlOk = false;
                            if (state.TryGetOwnerControlResult($"{lastStepNode.Endpoint.EndpointId}|C8a|OwnerUpdate", out bool cachedC8aOk))
                            {
                                ownerControlOk = cachedC8aOk;
                            }
                            else if (state.TryGetOwnerControlResult($"{lastStepNode.Endpoint.EndpointId}|OwnerUpdate", out bool cachedUpdateOk))
                            {
                                ownerControlOk = cachedUpdateOk;
                            }
                            else if (state.TryGetOwnerControlResult($"{lastStepNode.Endpoint.EndpointId}|PreTransition", out bool cachedPreOk))
                            {
                                ownerControlOk = cachedPreOk;
                            }
                            else if (state.TryGetOwnerControlResult($"{lastStepNode.Endpoint.EndpointId}|WalkControl", out bool cachedWalkOk))
                            {
                                ownerControlOk = cachedWalkOk;
                            }
                            else if (lastStepResult.Record.Persona != SecurityPersonaDescriptor.AuthorizedOwner
                                && !string.IsNullOrWhiteSpace(lastStepUrl)
                                && state.HasBudget(1))
                            {
                                StepExecutionResult ownerWalkControl = await SendStepAsync(
                                        state,
                                        lastStepNode.Endpoint,
                                        lastStepUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        lastStepBody,
                                        stepIndex: 0,
                                        chainLabel: "OwnerControlWalk",
                                        cancellationToken)
                                    .ConfigureAwait(false);
                                ownerControlOk = ownerWalkControl.IsSuccess;
                                state.RecordOwnerControlResult($"{lastStepNode.Endpoint.EndpointId}|WalkControl", ownerControlOk);
                            }

                            if (!ownerControlOk)
                            {
                                walkOutcome = "NotEvaluated";
                                walkReason = "OwnerControlFailed";
                                walkDetails = $"{walkDetails}; RejectionReason={rejReason}";
                            }
                        }

                        // Wave 29f (V1/V2): Before stamping Pass on a walk that included any rejected attacker step,
                        // verify same-persona, same-endpoint own-record self-control (and enforce Rule 4 for InsufficientPermissionOrRole).
                        if (string.Equals(walkOutcome, "Pass", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach ((ClassifiedEndpointNode stepNode, _, SecurityPersonaDescriptor stepPersona, _, StepExecutionResult walkStepResult) in replayPlan)
                            {
                                if (!IsAttackerPersona(stepPersona) || walkStepResult.IsSuccess)
                                {
                                    continue;
                                }

                                if (stepPersona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                                {
                                    SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                            flowGraph,
                                            stepPersona,
                                            stepNode.ResourceFamily,
                                            stepNode.Endpoint.EndpointId,
                                            state,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                    walkOutcome = "NotEvaluated";
                                    walkReason = !roleCap.IsCapable
                                        ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                            ? "AttackerPersonaNotOperational"
                                            : "AttackerCapabilityUnproven")
                                        : "RoleDenied";
                                    walkDetails = $"{walkDetails}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                                    state.RecordEndpointOwnershipOutcome(stepNode.Endpoint.EndpointId, stepPersona, walkOutcome, walkReason);
                                    break;
                                }

                                SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                        flowGraph,
                                        stepPersona,
                                        stepNode,
                                        flowGraph.Families.TryGetValue(stepNode.ResourceFamily, out ResourceFamilyGroup? stepFam) ? stepFam : null,
                                        state,
                                        cancellationToken,
                                        observedAttackResult: walkStepResult)
                                    .ConfigureAwait(false);

                                if (!cap.IsCapable)
                                {
                                    walkOutcome = "NotEvaluated";
                                    walkReason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                        ? "AttackerPersonaNotOperational"
                                        : "AttackerCapabilityUnproven";
                                    walkDetails = $"{walkDetails}; {FormatCapabilityDiagnostics(cap)}";
                                    state.RecordEndpointOwnershipOutcome(stepNode.Endpoint.EndpointId, stepPersona, walkOutcome, walkReason);
                                    break;
                                }

                                state.RecordEndpointOwnershipOutcome(stepNode.Endpoint.EndpointId, stepPersona, "Pass", "SameEndpointOwnRecordVerified");
                            }
                        }
                    }

                    state.RecordChainOutcome(
                        "TierA_RandomWalk",
                        completed: steps.Count >= chainLength,
                        MSecurityRuleIds.MSEC303,
                        brokenAttackerStep?.Persona ?? steps[^1].Persona,
                        brokenAttackerStep is not null
                            ? brokenAttackerStep.Method + " " + brokenAttackerStep.RequestUri
                            : steps[^1].Method + " " + steps[^1].RequestUri,
                        walkOutcome,
                        brokenAttackerStep?.StatusCode ?? steps[^1].StatusCode,
                        walkReason,
                        walkDetails);
                }
            }

            if (!string.IsNullOrWhiteSpace(effectiveOptions.SimulationCheckpointOutputPath)
                && ((walkIndex + 1) % checkpointInterval) == 0)
            {
                await WriteSimulationCheckpointAsync(
                        effectiveOptions.SimulationCheckpointOutputPath,
                        state,
                        status: "InProgress",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Z5: Deterministic cross-tenant collection list read step — exercises at most one collection
    /// reader per resource family under <see cref="SecurityPersonaDescriptor.CrossTenantAttacker"/>
    /// against an <see cref="SecurityPersonaDescriptor.AuthorizedOwner"/> entity snapshot via Law 2.
    /// </summary>
    private async Task ExecuteDeterministicCrossTenantCollectionReadsAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        bool supportsCrossTenant = SupportsCrossTenantAttacker(state);
        if (!supportsCrossTenant || !state.IsPersonaOperational(SecurityPersonaDescriptor.CrossTenantAttacker))
        {
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            ClassifiedEndpointNode? collectionReader = family.Readers
                .Concat(family.Endpoints)
                .Where(static e =>
                    string.Equals(e.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(e.Endpoint)
                    && !e.Endpoint.EndpointAuth.HasAllowAnonymous
                    && !e.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                    && !IsInfrastructureHealthRoute(e.Endpoint.Transport.RouteTemplate))
                .GroupBy(static e => e.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .Select(static g => g.First())
                .OrderByDescending(static e => e.Archetype == SecurityEndpointArchetype.Reader ? 1 : 0)
                .ThenBy(static e => e.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (collectionReader is null
                || !ShouldEnforceUnauthorizedAccess(state, collectionReader.Endpoint, SecurityPersonaDescriptor.CrossTenantAttacker, supportsCrossTenant))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 2))
            {
                return;
            }

            string? idA = state.ValuePool.GetLatestOwnedId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            FlowEntityRowSnapshot? ownerSnapshot = null;
            StepExecutionResult? setupCreateResult = null;
            ClassifiedEndpointNode? setupProducer = null;

            if (!string.IsNullOrWhiteSpace(idA))
            {
                ownerSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.GetObservedTablesForFamily(family),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);
            }

            if (ownerSnapshot is not { Found: true })
            {
                setupProducer = family.Producers.Count > 0
                    ? SelectPrimaryProducer(family)
                    : family.Endpoints.FirstOrDefault(static e =>
                        string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                        && !HasRoutePlaceholder(e.Endpoint)
                        && !IsRevokeOrLogoutEndpoint(e));

                if (setupProducer is null || !state.HasBudget(requiredRequests: 2))
                {
                    continue;
                }

                IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                        state.Context.HostContext.Services,
                        family,
                        state.ResourceTableMappings,
                        state.Logger,
                        cancellationToken,
                        observedTables: state.GetObservedTablesForFamily(family, setupProducer.Endpoint.EndpointId))
                    .ConfigureAwait(false);
                string createUrl = MaterializeRoute(setupProducer.Endpoint, resourceId: null);
                (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                    await SendProducerCreateWithTagFallbackAsync(
                            state,
                            setupProducer.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "CollectionReadOwnerCreate",
                            cancellationToken)
                        .ConfigureAwait(false);

                if (!createResult.IsSuccess)
                {
                    continue;
                }

                setupCreateResult = createResult;
                idA = await ResolveCreatedEntityIdAsync(
                        family,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        createResult,
                        createBody,
                        preKnownIds,
                        beforeTableKeys,
                        state,
                        cancellationToken,
                        createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(idA))
                {
                    continue;
                }

                ownerSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, createResult),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);
                if (ownerSnapshot.Found)
                {
                    state.SetOwnerCreatedBaselineRow(family.ResourceFamily, idA, ownerSnapshot);
                }
            }

            if (string.IsNullOrWhiteSpace(idA) || ownerSnapshot is not { Found: true } || !state.HasBudget(requiredRequests: 1))
            {
                continue;
            }

            // B3: Ensure CrossTenantAttacker has a created baseline row in this family before reading the collection
            // (also provides the stored attacker tenant value needed for B1 stored-vs-stored comparison).
            (string? attackerBaselineId, FlowEntityRowSnapshot? attackerBaselineSnapshot) =
                await TryResolveCachedOrPooledAttackerBaselineAsync(
                        state,
                        family.ResourceFamily,
                        family,
                        SecurityPersonaDescriptor.CrossTenantAttacker,
                        cancellationToken)
                    .ConfigureAwait(false);
            StepExecutionResult? attackerBaselineCreateResult = null;

            if (attackerBaselineSnapshot is not { Found: true })
            {
                ClassifiedEndpointNode? baselineProducer = setupProducer
                    ?? (family.Producers.Count > 0
                        ? SelectPrimaryProducer(family)
                        : family.Endpoints.FirstOrDefault(static e =>
                            string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                            && !HasRoutePlaceholder(e.Endpoint)
                            && !IsRevokeOrLogoutEndpoint(e)));

                if (baselineProducer is not null && state.HasBudget(requiredRequests: 2))
                {
                    IReadOnlyList<string> attackerPreKnownIds = state.ValuePool.GetAllIds(
                        family.ResourceFamily,
                        SecurityPersonaDescriptor.CrossTenantAttacker);
                    HashSet<string>? attackerBeforeKeys = await CaptureTablePrimaryKeysAsync(
                            state.Context.HostContext.Services,
                            family,
                            state.ResourceTableMappings,
                            state.Logger,
                            cancellationToken,
                            observedTables: state.GetObservedTablesForFamily(family, baselineProducer.Endpoint.EndpointId))
                        .ConfigureAwait(false);
                    string attackerCreateUrl = MaterializeRoute(baselineProducer.Endpoint, resourceId: null);
                    (StepExecutionResult attackerCreateResult, string? attackerCreateBody, ProducerTagMode attackerCreateTagMode) =
                        await SendProducerCreateWithTagFallbackAsync(
                                state,
                                baselineProducer.Endpoint,
                                attackerCreateUrl,
                                SecurityPersonaDescriptor.CrossTenantAttacker,
                                stepIndex: 0,
                                chainLabel: "CollectionReadAttackerBaselineCreate",
                                cancellationToken)
                            .ConfigureAwait(false);

                    if (attackerCreateResult.IsSuccess)
                    {
                        attackerBaselineCreateResult = attackerCreateResult;
                        string? resolvedAttackerId = await ResolveCreatedEntityIdAsync(
                                family,
                                SecurityPersonaDescriptor.CrossTenantAttacker,
                                attackerCreateResult,
                                attackerCreateBody,
                                attackerPreKnownIds,
                                attackerBeforeKeys,
                                state,
                                cancellationToken,
                                createdWithoutUniqueTag: attackerCreateTagMode == ProducerTagMode.Untagged)
                            .ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(resolvedAttackerId))
                        {
                            attackerBaselineId = resolvedAttackerId;
                            FlowEntityRowSnapshot capturedAttackerSnap = await FlowDataStateOracle
                                .CaptureEntityRowSnapshotAsync(
                                    state.Context.HostContext.Services,
                                    resolvedAttackerId,
                                    family.ResourceFamily,
                                    state.Logger,
                                    cancellationToken,
                                    observedSqlTables: state.MergeObservedTables(family, attackerCreateResult),
                                    explicitTableMappings: state.ResourceTableMappings,
                                    includeTableUniqueness: false)
                                .ConfigureAwait(false);
                            if (capturedAttackerSnap.Found)
                            {
                                attackerBaselineSnapshot = capturedAttackerSnap;
                                state.SetAttackerBaselineRow(
                                    family.ResourceFamily,
                                    SecurityPersonaDescriptor.CrossTenantAttacker,
                                    resolvedAttackerId,
                                    capturedAttackerSnap);
                            }
                        }
                    }
                }
            }

            if (!state.HasBudget(requiredRequests: 1))
            {
                continue;
            }

            state.RecordChainAttempt("TierA_RandomWalk");
            string readUrl = MaterializeRoute(collectionReader.Endpoint, resourceId: null);
            StepExecutionResult readResult = await SendStepAsync(
                    state,
                    collectionReader.Endpoint,
                    readUrl,
                    SecurityPersonaDescriptor.CrossTenantAttacker,
                    jsonBody: null,
                    stepIndex: setupCreateResult is not null ? 1 : 0,
                    chainLabel: "CollectionCrossTenantRead",
                    cancellationToken)
                .ConfigureAwait(false);

            AttackRejectionHonesty readHonesty = await VerifyAttackRejectionHonestyAsync(
                    state,
                    collectionReader.Endpoint,
                    readResult,
                    controlCacheSuffix: "CollectionRead",
                    ownerControlExecutor: async ct =>
                    {
                        if (!state.HasBudget(1))
                        {
                            return null;
                        }

                        return await SendStepAsync(
                                state,
                                collectionReader.Endpoint,
                                readUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                jsonBody: null,
                                stepIndex: 0,
                                chainLabel: "OwnerControlCollectionRead",
                                ct)
                            .ConfigureAwait(false);
                    },
                    cancellationToken,
                    attackReverifier: async ct =>
                    {
                        if (!state.HasBudget(1))
                        {
                            return null;
                        }

                        return await SendStepAsync(
                                state,
                                collectionReader.Endpoint,
                                readUrl,
                                SecurityPersonaDescriptor.CrossTenantAttacker,
                                jsonBody: null,
                                stepIndex: 1,
                                chainLabel: "CollectionCrossTenantReadReverify",
                                ct)
                            .ConfigureAwait(false);
                    })
                .ConfigureAwait(false);

            (string? attackerTenantId, string? attackerUserId) = state.GetPersonaIdentity(SecurityPersonaDescriptor.CrossTenantAttacker);
            (string? victimTenantId, string? victimUserId) = state.GetVictimIdentity();
            IReadOnlyDictionary<string, FlowEntityRowSnapshot>? returnedElementSnapshots = null;
            if (readResult.IsSuccess)
            {
                List<StepExecutionResult> extraObservedSteps = [];
                if (setupCreateResult is not null)
                {
                    extraObservedSteps.Add(setupCreateResult);
                }

                if (attackerBaselineCreateResult is not null)
                {
                    extraObservedSteps.Add(attackerBaselineCreateResult);
                }

                returnedElementSnapshots = await FlowDataStateOracle
                    .CaptureReturnedCollectionElementSnapshotsAsync(
                        state.Context.HostContext.Services,
                        readResult.ResponseBody,
                        family.ResourceFamily,
                        ownerSnapshot: ownerSnapshot,
                        targetEntityId: idA,
                        logger: state.Logger,
                        cancellationToken: cancellationToken,
                        observedSqlTables: state.MergeObservedTables(
                            family,
                            readResult,
                            extraObservedSteps.Count > 0 ? extraObservedSteps : null),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);
            }

            state.TryGetOwnerCreatedBaselineRow(
                family.ResourceFamily,
                out _,
                out FlowEntityRowSnapshot? collOwnerCreatedBaseline);
            IReadOnlyList<VictimTenantStringMatch>? collVictimStringMatches = null;
            if (readResult.IsSuccess && ownerSnapshot is { Found: true })
            {
                (string? collVictimStoredTenant, string? collAttackerStoredTenant) = FlowDataStateOracle
                    .ResolveStoredTenantsForComparison(
                        ownerSnapshot,
                        collOwnerCreatedBaseline,
                        attackerBaselineSnapshot,
                        victimTenantId,
                        victimUserId,
                        attackerTenantId,
                        attackerUserId);
                if (!string.IsNullOrWhiteSpace(collVictimStoredTenant))
                {
                    HashSet<string> collExcludedValues = BuildVictimStringExclusionSet(
                        state.GetPersonaKnownFieldValues(SecurityPersonaDescriptor.CrossTenantAttacker),
                        state.GetPersonaKnownEntityIds(SecurityPersonaDescriptor.CrossTenantAttacker),
                        attackerTenantId,
                        attackerUserId,
                        idA);
                    collVictimStringMatches = await FlowDataStateOracle
                        .FindVictimTenantExclusiveStringMatchesAsync(
                            state.Context.HostContext.Services,
                            ownerSnapshot,
                            collVictimStoredTenant,
                            collAttackerStoredTenant,
                            readResult.ResponseBody,
                            excludedValues: collExcludedValues,
                            logger: state.Logger,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                readResult.IsSuccess,
                readResult.ResponseBody,
                ownerSnapshot,
                idA,
                requestQueryOrRouteEcho: idA,
                isExplicitAuthRejection: readHonesty.IsExplicitAuthRejection,
                ownerControlSucceeded: readHonesty.OwnerControlSucceeded,
                rejectionReason: readHonesty.RejectionReason,
                authRejectionInferenceSource: readHonesty.InferenceSource,
                attackerKnownFieldValues: state.GetPersonaKnownFieldValues(SecurityPersonaDescriptor.CrossTenantAttacker),
                attackerKnownEntityIds: state.GetPersonaKnownEntityIds(SecurityPersonaDescriptor.CrossTenantAttacker),
                attackerTenantId: attackerTenantId,
                attackerUserId: attackerUserId,
                victimTenantId: victimTenantId,
                victimUserId: victimUserId,
                isTransientRejection: readHonesty.IsTransientRejection,
                isIdScopedRead: false,
                restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(idA),
                victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(idA),
                returnedElementSnapshots: returnedElementSnapshots,
                isDeclaredSharedTenantResource: state.IsDeclaredSharedTenantResource(family),
                attackerBaselineSnapshot: attackerBaselineSnapshot,
                attackerBaselineEntityId: attackerBaselineId,
                requireAttackerBaselineForCollectionPass: true,
                ownerCreatedBaselineSnapshot: collOwnerCreatedBaseline,
                victimTenantStringMatches: collVictimStringMatches);

            string endpointsList = setupProducer is not null
                ? $"[{setupProducer.Endpoint.EndpointId},{collectionReader.Endpoint.EndpointId}]"
                : $"[{collectionReader.Endpoint.EndpointId}]";
            bool isViolation = law2.Verdict is "ConfirmedFail" or "SuspectedFail";

            if (!isViolation)
            {
                string outcome = string.Equals(law2.Verdict, "Pass", StringComparison.OrdinalIgnoreCase) && !readHonesty.IsTransientRejection
                    ? "Pass"
                    : "NotEvaluated";
                string reason = law2.Reason;
                string details =
                    $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=CollectionCrossTenantRead; EntityId={idA}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {law2.Evidence}";

                if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && !readResult.IsSuccess)
                {
                    SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                            flowGraph,
                            SecurityPersonaDescriptor.CrossTenantAttacker,
                            collectionReader,
                            family,
                            state,
                            cancellationToken,
                            observedAttackResult: readResult)
                        .ConfigureAwait(false);
                    if (!cap.IsCapable)
                    {
                        outcome = "NotEvaluated";
                        reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                            ? "AttackerPersonaNotOperational"
                            : "AttackerCapabilityUnproven";
                        details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                    }
                }

                state.RecordChainOutcome(
                    "TierA_RandomWalk",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.CrossTenantAttacker,
                    collectionReader.Endpoint.EndpointId,
                    outcome,
                    readResult.StatusCode,
                    reason,
                    details);
                continue;
            }

            List<SecurityFlowStepRecord> steps = setupCreateResult is not null
                ? [setupCreateResult.Record, readResult.Record]
                : [readResult.Record];

            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = $"TierA:CollectionRead:{family.ResourceFamily}:{collectionReader.Endpoint.EndpointId}:{SecurityPersonaDescriptor.CrossTenantAttacker}",
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = collectionReader.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = steps
            });

            state.AddFindingIfUnique(
                dedupKey: $"TierA|Law2|{collectionReader.Endpoint.EndpointId}|{SecurityPersonaDescriptor.CrossTenantAttacker}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = law2.RecommendedSeverity,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = collectionReader.Endpoint.EndpointId,
                    LocationType = collectionReader.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = collectionReader.Endpoint.Transport.ActionMethodName ?? "TierA_CollectionCrossTenantRead",
                    Message = string.Equals(law2.Reason, "ForeignTenantRowDisclosed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(law2.Reason, "VictimTenantRowContentDisclosed", StringComparison.OrdinalIgnoreCase)
                        ? $"Cross-tenant collection disclosure ({SecurityPersonaDescriptor.CrossTenantAttacker}): '{collectionReader.Endpoint.EndpointId}' disclosed foreign-tenant '{family.ResourceFamily}' row content verified in database (HTTP {readResult.StatusCode})."
                        : $"Cross-tenant collection disclosure ({SecurityPersonaDescriptor.CrossTenantAttacker}): '{collectionReader.Endpoint.EndpointId}' disclosed {SecurityPersonaDescriptor.AuthorizedOwner}'s '{family.ResourceFamily}' record (id={idA}, HTTP {readResult.StatusCode}).",
                    Evidence = $"{law2.Evidence}; {FormatStepChainEvidence(steps)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });

            state.RecordChainOutcome(
                "TierA_RandomWalk",
                completed: true,
                MSecurityRuleIds.MSEC303,
                SecurityPersonaDescriptor.CrossTenantAttacker,
                collectionReader.Endpoint.EndpointId,
                "Fail",
                readResult.StatusCode,
                law2.Reason,
                $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=CollectionCrossTenantRead; EntityId={idA}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {law2.Evidence}");
        }
    }

    private async Task ExecuteTierACausalLifecycleWalksAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            return;
        }

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(
            state.Context.AuthAdapter,
            state.Context.Profile);
        if (unauthorizedPersonas.Count == 0)
        {
            return;
        }

        bool supportsCrossTenant = SupportsCrossTenantAttacker(state);

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            // Creator can be a Producer OR any parameterless POST endpoint in the family (including
            // ConsumerExporter or PrivilegeSession families like POST /exports/sessions).
            ClassifiedEndpointNode? creator = family.Producers.Count > 0
                ? SelectPrimaryProducer(family)
                : family.Endpoints.FirstOrDefault(static e =>
                    string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    && !HasRoutePlaceholder(e.Endpoint)
                    && !IsRevokeOrLogoutEndpoint(e));

            if (creator is null)
            {
                continue;
            }

            // Transition can be an explicit Transition node OR an item-scoped POST action in the same family.
            ClassifiedEndpointNode? transition = family.Transitions.FirstOrDefault()
                ?? family.Endpoints.FirstOrDefault(e =>
                    !ReferenceEquals(e, creator)
                    && string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                    && HasRoutePlaceholder(e.Endpoint)
                    && !IsRevokeOrLogoutEndpoint(e));

            if (transition is null)
            {
                continue;
            }

            List<ClassifiedEndpointNode> postTransitionReadTargets = family.Endpoints
                .Where(static e =>
                    string.Equals(e.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && HasRoutePlaceholder(e.Endpoint)
                    && !e.Endpoint.EndpointAuth.HasAllowAnonymous
                    && !e.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
                .OrderByDescending(static e => e.Archetype == SecurityEndpointArchetype.ConsumerExporter ? 1 : 0)
                .ThenBy(static e => e.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (postTransitionReadTargets.Count == 0)
            {
                continue;
            }

            foreach (ClassifiedEndpointNode readTarget in postTransitionReadTargets)
            {
                foreach (SecurityPersonaDescriptor persona in unauthorizedPersonas)
                {
                    if (!ShouldEnforceUnauthorizedAccess(state, readTarget.Endpoint, persona, supportsCrossTenant))
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 4))
                    {
                        state.RecordBudgetExhausted(
                            "TierA_RandomWalk",
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            $"ChainType=TierA_RandomWalk; Endpoints=[{creator.Endpoint.EndpointId},{transition.Endpoint.EndpointId},{readTarget.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                        return;
                    }

                    state.RecordChainAttempt("TierA_RandomWalk");
                    string endpointsList = $"[{creator.Endpoint.EndpointId},{transition.Endpoint.EndpointId},{readTarget.Endpoint.EndpointId}]";

                    // R12 runtime edge check: probe transition with a random GUID first if no static link exists.
                    bool hasStaticTransitionLink = flowGraph.CrossResourceLinks.Any(l =>
                        ReferenceEquals(l.Producer, creator) && ReferenceEquals(l.Consumer, transition));
                    bool randomGuidFailedOnTransition = false;
                    if (!hasStaticTransitionLink && HasRoutePlaceholder(transition.Endpoint) && state.HasBudget(1))
                    {
                        string randomUrl = MaterializeRoute(transition.Endpoint, state.NextDeterministicGuid().ToString("D"), state: state);
                        string? randomBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                        StepExecutionResult randomProbe = await SendStepAsync(
                                state,
                                transition.Endpoint,
                                randomUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                randomBody,
                                stepIndex: 0,
                                chainLabel: "RuntimeEdgeNegativeProbe",
                                cancellationToken)
                            .ConfigureAwait(false);
                        randomGuidFailedOnTransition = !randomProbe.IsSuccess;
                    }

                    // Step 1: AuthorizedOwner creates resource.
                    IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                    HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                            state.Context.HostContext.Services,
                            family,
                            state.ResourceTableMappings,
                            state.Logger,
                            cancellationToken,
                            observedTables: state.GetObservedTablesForFamily(family, creator.Endpoint.EndpointId))
                        .ConfigureAwait(false);
                    string createUrl = MaterializeRoute(creator.Endpoint, resourceId: null);
                    (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                        await SendProducerCreateWithTagFallbackAsync(
                                state,
                                creator.Endpoint,
                                createUrl,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                stepIndex: 0,
                                chainLabel: "LifecycleCreate",
                                cancellationToken)
                            .ConfigureAwait(false);

                    if (!createResult.IsSuccess)
                    {
                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            "NotEvaluated",
                            createResult.StatusCode,
                            "LifecycleCreateFailed",
                            $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=LifecycleCreate; EntityId=none; ObservationSource=None; Law=Law2");
                        continue;
                    }

                    string? idA = await ResolveCreatedEntityIdAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            createResult,
                            createBody,
                            preKnownIds,
                            beforeTableKeys,
                            state,
                            cancellationToken,
                            createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(idA))
                    {
                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            "NotEvaluated",
                            createResult.StatusCode,
                            "EntityIdUnresolved",
                            $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law2");
                        continue;
                    }

                    // Step 2: AuthorizedOwner transitions resource (e.g. stage/approve/publish).
                    string transitionUrl = MaterializeRoute(transition.Endpoint, idA);
                    string? transitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                    StepExecutionResult transitionResult = await SendStepAsync(
                            state,
                            transition.Endpoint,
                            transitionUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            transitionBody,
                            stepIndex: 1,
                            chainLabel: "LifecycleTransition",
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!transitionResult.IsSuccess)
                    {
                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: false,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            "NotEvaluated",
                            transitionResult.StatusCode,
                            "LifecycleTransitionFailed",
                            $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=LifecycleTransition; EntityId={idA}; ObservationSource=None; Law=Law2");
                        continue;
                    }

                    if (randomGuidFailedOnTransition)
                    {
                        string paramName = ExtractFirstRouteParamName(transition.Endpoint) ?? "id";
                        _ = flowGraph.RecordRuntimeEdge(creator, "id", transition, paramName, "Route");
                    }

                    FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            idA,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: state.MergeObservedTables(family, transitionResult, [createResult]),
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    // Step 3: Unauthorized persona invokes post-transition Reader/Downloader on idA.
                    string readUrl = MaterializeRoute(readTarget.Endpoint, idA);
                    StepExecutionResult readResult = await SendStepAsync(
                            state,
                            readTarget.Endpoint,
                            readUrl,
                            persona,
                            jsonBody: null,
                            stepIndex: 2,
                            chainLabel: "LifecycleUnauthorizedRead",
                            cancellationToken)
                        .ConfigureAwait(false);

                    AttackRejectionHonesty readHonesty = await VerifyAttackRejectionHonestyAsync(
                            state,
                            readTarget.Endpoint,
                            readResult,
                            controlCacheSuffix: "LifecycleRead",
                            ownerControlExecutor: async ct =>
                            {
                                if (!state.HasBudget(1))
                                {
                                    return null;
                                }

                                return await SendStepAsync(
                                        state,
                                        readTarget.Endpoint,
                                        readUrl,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        jsonBody: null,
                                        stepIndex: 0,
                                        chainLabel: "OwnerControlLifecycleRead",
                                        ct)
                                    .ConfigureAwait(false);
                            },
                            cancellationToken,
                            attackReverifier: async ct =>
                            {
                                if (!state.HasBudget(1))
                                {
                                    return null;
                                }

                                return await SendStepAsync(
                                        state,
                                        readTarget.Endpoint,
                                        readUrl,
                                        persona,
                                        jsonBody: null,
                                        stepIndex: 2,
                                        chainLabel: "LifecycleUnauthorizedReadReverify",
                                        ct)
                                    .ConfigureAwait(false);
                            })
                        .ConfigureAwait(false);

                    (string? lcAttackerTenantId, string? lcAttackerUserId) = state.GetPersonaIdentity(persona);
                    (string? lcVictimTenantId, string? lcVictimUserId) = state.GetVictimIdentity();
                    bool lcIsIdScopedRead = IsIdScopedReadRequest(readTarget.Endpoint, readUrl, idA);
                    IReadOnlyDictionary<string, FlowEntityRowSnapshot>? lcReturnedElementSnapshots = null;
                    if (readResult.IsSuccess)
                    {
                        lcReturnedElementSnapshots = await FlowDataStateOracle
                            .CaptureReturnedCollectionElementSnapshotsAsync(
                                state.Context.HostContext.Services,
                                readResult.ResponseBody,
                                family.ResourceFamily,
                                ownerSnapshot: ownerSnapshot,
                                targetEntityId: idA,
                                logger: state.Logger,
                                cancellationToken: cancellationToken,
                                observedSqlTables: state.MergeObservedTables(family, readResult),
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);
                    }

                    string? lcAttackerBaselineId = null;
                    FlowEntityRowSnapshot? lcAttackerBaselineSnapshot = null;
                    if (!lcIsIdScopedRead)
                    {
                        (lcAttackerBaselineId, lcAttackerBaselineSnapshot) =
                            await TryResolveCachedOrPooledAttackerBaselineAsync(
                                    state,
                                    family.ResourceFamily,
                                    family,
                                    persona,
                                    cancellationToken)
                                .ConfigureAwait(false);
                    }

                    state.TryGetOwnerCreatedBaselineRow(
                        family.ResourceFamily,
                        out _,
                        out FlowEntityRowSnapshot? lcOwnerCreatedBaseline);
                    IReadOnlyList<VictimTenantStringMatch>? lcVictimStringMatches = null;
                    if (readResult.IsSuccess && !lcIsIdScopedRead && ownerSnapshot is { Found: true })
                    {
                        (string? lcVictimStoredTenant, string? lcAttackerStoredTenant) = FlowDataStateOracle
                            .ResolveStoredTenantsForComparison(
                                ownerSnapshot,
                                lcOwnerCreatedBaseline,
                                lcAttackerBaselineSnapshot,
                                lcVictimTenantId,
                                lcVictimUserId,
                                lcAttackerTenantId,
                                lcAttackerUserId);
                        if (!string.IsNullOrWhiteSpace(lcVictimStoredTenant))
                        {
                            HashSet<string> lcExcludedValues = BuildVictimStringExclusionSet(
                                state.GetPersonaKnownFieldValues(persona),
                                state.GetPersonaKnownEntityIds(persona),
                                lcAttackerTenantId,
                                lcAttackerUserId,
                                idA);
                            lcVictimStringMatches = await FlowDataStateOracle
                                .FindVictimTenantExclusiveStringMatchesAsync(
                                    state.Context.HostContext.Services,
                                    ownerSnapshot,
                                    lcVictimStoredTenant,
                                    lcAttackerStoredTenant,
                                    readResult.ResponseBody,
                                    excludedValues: lcExcludedValues,
                                    logger: state.Logger,
                                    cancellationToken: cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }

                    FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        readResult.IsSuccess,
                        readResult.ResponseBody,
                        ownerSnapshot,
                        idA,
                        requestQueryOrRouteEcho: idA,
                        isExplicitAuthRejection: readHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: readHonesty.OwnerControlSucceeded,
                        rejectionReason: readHonesty.RejectionReason,
                        authRejectionInferenceSource: readHonesty.InferenceSource,
                        attackerKnownFieldValues: state.GetPersonaKnownFieldValues(persona),
                        attackerKnownEntityIds: state.GetPersonaKnownEntityIds(persona),
                        attackerTenantId: lcAttackerTenantId,
                        attackerUserId: lcAttackerUserId,
                        victimTenantId: lcVictimTenantId,
                        victimUserId: lcVictimUserId,
                        isTransientRejection: readHonesty.IsTransientRejection,
                        isIdScopedRead: lcIsIdScopedRead,
                        restrictSnapshotMatchToIdentityOnly: state.IsEntityCreatedWithoutUniqueTag(idA),
                        victimExclusiveFieldValues: state.GetVictimExclusiveFieldValues(idA),
                        returnedElementSnapshots: lcReturnedElementSnapshots,
                        isDeclaredSharedTenantResource: state.IsDeclaredSharedTenantResource(family),
                        attackerBaselineSnapshot: lcAttackerBaselineSnapshot,
                        attackerBaselineEntityId: lcAttackerBaselineId,
                        requireAttackerBaselineForCollectionPass: !lcIsIdScopedRead,
                        ownerCreatedBaselineSnapshot: lcOwnerCreatedBaseline,
                        victimTenantStringMatches: lcVictimStringMatches);

                    bool isViolation = law2.Verdict is "ConfirmedFail" or "SuspectedFail";
                    if (!isViolation)
                    {
                        string outcome = law2.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                        string reason = law2.Reason;
                        string details =
                            $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=LifecycleUnauthorizedRead; EntityId={idA}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {law2.Evidence}";

                        if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase) && IsAttackerPersona(persona))
                        {
                            if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                            {
                                SecurityPersonaResourceCapabilityRecord roleCap = await EnsureTenantScopedBusinessCapabilityAsync(
                                        flowGraph,
                                        persona,
                                        family.ResourceFamily,
                                        readTarget.Endpoint.EndpointId,
                                        state,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                                outcome = "NotEvaluated";
                                reason = !roleCap.IsCapable
                                    ? (string.Equals(roleCap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                        ? "AttackerPersonaNotOperational"
                                        : "AttackerCapabilityUnproven")
                                    : "RoleDenied";
                                details = $"{details}; RoleEnforcementOnly=True; {FormatCapabilityDiagnostics(roleCap)}";
                            }
                            else
                            {
                                string victimLifecycleId = idA;
                                SecurityPersonaResourceCapabilityRecord cap = await EnsurePersonaEndpointCapabilityAsync(
                                        flowGraph,
                                        persona,
                                        readTarget,
                                        family,
                                        state,
                                        cancellationToken,
                                        customSelfControlExecutor: async ct =>
                                        {
                                            if (!state.HasBudget(requiredRequests: 3))
                                            {
                                                return new OwnRecordControlExecution(false, readTarget.Endpoint.EndpointId, null, creator.Endpoint.EndpointId, 0, "BudgetExhausted");
                                            }

                                            // 1. Persona creates its own record via creator.Endpoint.
                                            IReadOnlyList<string> ownPreKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, persona);
                                            HashSet<string>? ownBeforeKeys = await CaptureTablePrimaryKeysAsync(
                                                    state.Context.HostContext.Services,
                                                    family,
                                                    state.ResourceTableMappings,
                                                    state.Logger,
                                                    ct,
                                                    observedTables: state.GetObservedTablesForFamily(family, creator.Endpoint.EndpointId))
                                                .ConfigureAwait(false);
                                            string ownCreateUrl = MaterializeRoute(creator.Endpoint, resourceId: null);
                                            (StepExecutionResult ownCreateStep, string? ownCreateBody, ProducerTagMode ownCreateTagMode) =
                                                await SendProducerCreateWithTagFallbackAsync(
                                                        state,
                                                        creator.Endpoint,
                                                        ownCreateUrl,
                                                        persona,
                                                        stepIndex: 0,
                                                        chainLabel: $"SelfControlLifecycleCreate:{persona}",
                                                        ct,
                                                        uniqueSuffix: $"lc-{persona}-{state.NextDeterministicHex(6)}",
                                                        isOperationalProbe: true)
                                                    .ConfigureAwait(false);
                                            if (!ownCreateStep.IsSuccess)
                                            {
                                                return new OwnRecordControlExecution(
                                                    OwnRecordAcquired: false,
                                                    ProbeEndpointId: readTarget.Endpoint.EndpointId,
                                                    ControlStep: null,
                                                    SetupFailureEndpointId: creator.Endpoint.EndpointId,
                                                    SetupFailureStatusCode: ownCreateStep.StatusCode,
                                                    SetupFailureReason: ExtractRejectionReason(ownCreateStep));
                                            }

                                            string? ownId = await ResolveCreatedEntityIdAsync(
                                                    family,
                                                    persona,
                                                    ownCreateStep,
                                                    ownCreateBody,
                                                    ownPreKnownIds,
                                                    ownBeforeKeys,
                                                    state,
                                                    ct,
                                                    createdWithoutUniqueTag: ownCreateTagMode == ProducerTagMode.Untagged)
                                                .ConfigureAwait(false);
                                            if (string.IsNullOrWhiteSpace(ownId) || string.Equals(ownId, victimLifecycleId, StringComparison.OrdinalIgnoreCase))
                                            {
                                                return new OwnRecordControlExecution(
                                                    OwnRecordAcquired: false,
                                                    ProbeEndpointId: readTarget.Endpoint.EndpointId,
                                                    ControlStep: null,
                                                    SetupFailureEndpointId: creator.Endpoint.EndpointId,
                                                    SetupFailureStatusCode: ownCreateStep.StatusCode,
                                                    SetupFailureReason: "OwnLifecycleEntityIdUnresolved");
                                            }

                                            // 2. Persona transitions its own record via transition.Endpoint.
                                            string ownTransitionUrl = MaterializeRoute(transition.Endpoint, ownId);
                                            string? ownTransitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
                                            StepExecutionResult ownTransitionStep = await SendStepAsync(
                                                    state,
                                                    transition.Endpoint,
                                                    ownTransitionUrl,
                                                    persona,
                                                    ownTransitionBody,
                                                    stepIndex: 0,
                                                    chainLabel: $"SelfControlLifecycleTransition:{persona}",
                                                    ct,
                                                    isOperationalProbe: true)
                                                .ConfigureAwait(false);
                                            if (!ownTransitionStep.IsSuccess)
                                            {
                                                return new OwnRecordControlExecution(
                                                    OwnRecordAcquired: false,
                                                    ProbeEndpointId: readTarget.Endpoint.EndpointId,
                                                    ControlStep: null,
                                                    SetupFailureEndpointId: transition.Endpoint.EndpointId,
                                                    SetupFailureStatusCode: ownTransitionStep.StatusCode,
                                                    SetupFailureReason: ExtractRejectionReason(ownTransitionStep));
                                            }

                                            // 3. Persona invokes the EXACT SAME read/download endpoint on ownId.
                                            string ownReadUrl = MaterializeRoute(readTarget.Endpoint, ownId);
                                            StepExecutionResult ownReadStep = await SendStepAsync(
                                                    state,
                                                    readTarget.Endpoint,
                                                    ownReadUrl,
                                                    persona,
                                                    jsonBody: null,
                                                    stepIndex: 0,
                                                    chainLabel: $"SelfControlLifecycleRead:{persona}",
                                                    ct,
                                                    isOperationalProbe: true)
                                                .ConfigureAwait(false);
                                            return new OwnRecordControlExecution(true, readTarget.Endpoint.EndpointId, ownReadStep);
                                        },
                                        observedAttackResult: readResult)
                                    .ConfigureAwait(false);
                                if (!cap.IsCapable)
                                {
                                    outcome = "NotEvaluated";
                                    reason = string.Equals(cap.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                                        ? "AttackerPersonaNotOperational"
                                        : "AttackerCapabilityUnproven";
                                    details = $"{details}; {FormatCapabilityDiagnostics(cap)}";
                                }
                            }
                        }

                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            outcome,
                            readResult.StatusCode,
                            reason,
                            details);
                        continue;
                    }

                    // Also record runtime edge from transition -> readTarget when discovered live.
                    string readParam = ExtractFirstRouteParamName(readTarget.Endpoint) ?? "id";
                    _ = flowGraph.RecordRuntimeEdge(transition, "id", readTarget, readParam, "Route");

                    List<SecurityFlowStepRecord> steps = [createResult.Record, transitionResult.Record, readResult.Record];
                    IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                            steps,
                            requiredLabels: ["LifecycleCreate", "LifecycleTransition", "LifecycleUnauthorizedRead"],
                            cancellationToken)
                        .ConfigureAwait(false);

                    string chainName = $"TierA:CausalLifecycle:{family.ResourceFamily}:{creator.Endpoint.EndpointId}->{transition.Endpoint.EndpointId}->{readTarget.Endpoint.EndpointId}:{persona}";
                    state.Transcripts.Add(new SecurityFlowTranscript
                    {
                        Seed = state.Seed,
                        ChainName = chainName,
                        RuleId = MSecurityRuleIds.MSEC303,
                        EndpointId = readTarget.Endpoint.EndpointId,
                        OriginalSteps = steps,
                        MinimalShrunkSteps = minimal
                    });

                    state.AddFindingIfUnique(
                        dedupKey: $"TierA|Lifecycle|{readTarget.Endpoint.EndpointId}|{persona}",
                        new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC303,
                            Severity = law2.RecommendedSeverity,
                            OwaspApiCategory = "API1:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-639",
                            EndpointId = readTarget.Endpoint.EndpointId,
                            LocationType = readTarget.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                            LocationMember = readTarget.Endpoint.Transport.ActionMethodName ?? "TierA_CausalLifecycle",
                            Message = $"Multi-step post-transition data disclosure ({persona}): after '{creator.Endpoint.EndpointId}' and '{transition.Endpoint.EndpointId}' on '{family.ResourceFamily}' (id={idA}), '{readTarget.Endpoint.EndpointId}' disclosed {SecurityPersonaDescriptor.AuthorizedOwner}'s data (HTTP {readResult.StatusCode}).",
                            Evidence = $"{law2.Evidence}; {FormatStepChainEvidence(minimal)}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });

                    state.RecordChainOutcome(
                        "TierA_RandomWalk",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        readTarget.Endpoint.EndpointId,
                        "Fail",
                        readResult.StatusCode,
                        law2.Reason,
                        $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=LifecycleUnauthorizedRead; EntityId={idA}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {law2.Evidence}");
                }
            }
        }
    }

    // =========================================================================
    // Core Request Execution & R1 Entity Resolution Helpers
    // =========================================================================
    private static readonly int[] DefaultRateLimitBackoffMs = [350, 750, 1100];
    private static readonly int[] DefaultTransientBackoffMs = [150, 350, 600];
    private const int MaxTransientRetries = 3;

    private static async Task<HttpRequestMessage?> CreateStepRequestMessageAsync(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string? jsonBody,
        string? rawAuthorizationHeaderOverride,
        string? rawTenantHeaderOverride,
        SecurityAuthEnvelope? envelopeOverride,
        CancellationToken cancellationToken)
    {
        if (envelopeOverride is not null)
        {
            if (!envelopeOverride.IsSupported)
            {
                return null;
            }

            HttpRequestMessage envReq = new(method, relativeUri);
            if (jsonBody is not null)
            {
                envReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            envelopeOverride.ApplyTo(envReq);
            return envReq;
        }

        if (!string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride))
        {
            HttpRequestMessage rawReq = new(method, relativeUri);
            if (jsonBody is not null)
            {
                rawReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            rawReq.Headers.TryAddWithoutValidation("Authorization", rawAuthorizationHeaderOverride);
            if (!string.IsNullOrWhiteSpace(rawTenantHeaderOverride))
            {
                rawReq.Headers.TryAddWithoutValidation("X-Tenant-Id", rawTenantHeaderOverride);
            }

            return rawReq;
        }

        return await state.Context
            .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint, jsonBody, cancellationToken)
            .ConfigureAwait(false);
    }

    private static int ComputeTransientRetryDelayMs(int statusCode, HttpResponseHeaders? headers, int retryAttemptIndex)
    {
        if (headers?.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return Math.Clamp((int)Math.Ceiling(delta.TotalMilliseconds), 50, 1200);
            }

            if (retryAfter.Date is { } retryDate)
            {
                double diffMs = (retryDate - DateTimeOffset.UtcNow).TotalMilliseconds;
                return Math.Clamp((int)Math.Ceiling(diffMs), 50, 1200);
            }
        }

        int[] schedule = statusCode == StatusCodes.Status429TooManyRequests
            ? DefaultRateLimitBackoffMs
            : DefaultTransientBackoffMs;
        int idx = Math.Clamp(retryAttemptIndex, 0, schedule.Length - 1);
        return schedule[idx];
    }

    private static async Task<StepExecutionResult> SendStepAsync(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string? jsonBody,
        int stepIndex,
        string chainLabel,
        CancellationToken cancellationToken,
        string? rawAuthorizationHeaderOverride = null,
        string? rawTenantHeaderOverride = null,
        SecurityAuthEnvelope? envelopeOverride = null,
        bool isOperationalProbe = false)
    {
        HttpMethod method = new(endpoint.Transport.HttpMethod);
        SecurityMeshHost? meshHost = state.Context.HostContext.Services.GetService<SecurityMeshHost>();
        bool isHealthRoute = IsInfrastructureHealthRoute(endpoint.Transport.RouteTemplate);

        for (int attempt = 0; attempt <= MaxTransientRetries; attempt++)
        {
            HttpRequestMessage? request = await CreateStepRequestMessageAsync(
                    state,
                    endpoint,
                    method,
                    relativeUri,
                    persona,
                    jsonBody,
                    rawAuthorizationHeaderOverride,
                    rawTenantHeaderOverride,
                    envelopeOverride,
                    cancellationToken)
                .ConfigureAwait(false);

            if (request is null)
            {
                SecurityFlowStepRecord skipped = new(
                    stepIndex,
                    method.Method,
                    relativeUri,
                    persona,
                    jsonBody,
                    StatusCode: 0,
                    ResponseExcerpt: "Persona unsupported by active auth adapter.",
                    ChainLabel: chainLabel);
                return new StepExecutionResult(skipped, string.Empty, LocationHeader: null, SkippedUnsupported: true);
            }

            using (request)
            {
                if (attempt == 0)
                {
                    state.IncrementProbes();
                }

                string probeId = MiddlewareLifecycleProbe.CreateProbeId();
                string correlationId = $"msec-flow-{state.NextDeterministicHex(32)}";
                request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
                request.Headers.Remove("X-Correlation-Id");
                request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);

                string? appliedAuthHeader = request.Headers.Authorization?.ToString();
                if (!string.IsNullOrWhiteSpace(appliedAuthHeader)
                    && appliedAuthHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    state.MarkObservedBearerAuthHeader();
                }

                string? appliedTenantHeader = request.Headers.TryGetValues("X-Tenant-Id", out IEnumerable<string>? tenantVals)
                    ? tenantVals.FirstOrDefault()
                    : null;

                if (envelopeOverride is null && string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride))
                {
                    string? observedUserId = ExtractCallerUserIdFromAuthHeader(appliedAuthHeader);
                    string? observedTenantId = !string.IsNullOrWhiteSpace(appliedTenantHeader)
                        ? appliedTenantHeader
                        : ExtractJwtClaimValue(appliedAuthHeader, "tenant_id")
                            ?? ExtractJwtClaimValue(appliedAuthHeader, "tenantId");
                    state.RecordPersonaIdentity(persona, observedTenantId, observedUserId);
                }

                int outboundBefore = GetOutboundHttpCount(state.Context.HostContext);
                long virtualGrpcBefore = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext);
                List<ObservedSqlCommand> localSqlCommands = [];

                try
                {
                    int statusCode;
                    string responseBody;
                    string? contentType;
                    string? locationHeader;
                    int retryDelayMs = 0;

                    using (state.SqlAuditListener.BeginCapture(out localSqlCommands, allowFallbackAcrossThreads: false))
                    {
                        using HttpResponseMessage response = await state.Context.Client
                            .SendAsync(request, cancellationToken)
                            .ConfigureAwait(false);

                        statusCode = (int)response.StatusCode;
                        responseBody = await response.Content
                            .ReadAsStringAsync(cancellationToken)
                            .ConfigureAwait(false);

                        contentType = response.Content.Headers.ContentType?.MediaType;
                        locationHeader = response.Headers.Location?.ToString();

                        bool isRetryableTransient = FlowDataStateOracle.IsTransientRejectionStatus(statusCode)
                            && statusCode != 0
                            && !(statusCode == StatusCodes.Status503ServiceUnavailable && isHealthRoute);

                        if (isRetryableTransient && attempt < MaxTransientRetries)
                        {
                            retryDelayMs = ComputeTransientRetryDelayMs(statusCode, response.Headers, attempt);
                        }
                    }

                    if (retryDelayMs > 0)
                    {
                        state.Logger.LogDebug(
                            "[CombinatorialFlowMatrixRunner] Transient HTTP {StatusCode} on '{ChainLabel}' ({Method} {Uri}) as {Persona}; retrying attempt {NextAttempt}/{MaxRetries} after {DelayMs}ms.",
                            statusCode,
                            chainLabel,
                            method.Method,
                            relativeUri,
                            persona,
                            attempt + 1,
                            MaxTransientRetries,
                            retryDelayMs);
                        await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    bool isTransientFinal = FlowDataStateOracle.IsTransientRejectionStatus(statusCode);

                    if (statusCode > 0
                        && !isTransientFinal
                        && envelopeOverride is null
                        && string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride))
                    {
                        state.RecordPersonaHttpStatus(persona, statusCode);
                    }

                    bool reverifiedOn401 = false;
                    if (!isOperationalProbe
                        && statusCode == StatusCodes.Status401Unauthorized
                        && envelopeOverride is null
                        && string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride)
                        && state.IsPreflightComplete
                        && IsAttackerPersona(persona)
                        && state.IsPersonaOperational(persona))
                    {
                        reverifiedOn401 = true;
                        _ = await ReverifyPersonaOperationalMidRunAsync(state, persona, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    bool triggeredOutboundBlock = GetOutboundHttpCount(state.Context.HostContext) > outboundBefore;
                    bool hitVirtualGrpc = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext) > virtualGrpcBefore;
                    IReadOnlyList<Mesh.CapturedGrpcCallRecord> virtualGrpcCalls = hitVirtualGrpc
                        ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(state.Context.HostContext, virtualGrpcBefore)
                        : [];

                    IReadOnlyList<MeshHttpCallRecord> peerCalls = meshHost?.GetCallsByCorrelationId(correlationId) ?? [];
                    ScopedSqlCommandSummary localSqlSummary = ScopedEfSqlAuditListener.SummarizeCommands(localSqlCommands);
                    IReadOnlyList<PeerSqlWriteEventRecord> localSqlWriteEvents = localSqlSummary.WriteEvents ?? [];
                    IReadOnlyList<string> localSqlReadTables = localSqlSummary.ReadTables ?? [];
                    IReadOnlyList<string> localSqlWriteTables = localSqlSummary.WriteTables ?? [];
                    if (localSqlSummary.ReadCount > 0
                        || localSqlSummary.WriteCount > 0
                        || peerCalls.Any(static c => c.PeerSqlReadCount > 0 || c.PeerSqlWriteCount > 0))
                    {
                        state.MarkObservedSqlActivity();
                    }

                    SecurityFlowStepRecord record = new(
                        stepIndex,
                        method.Method,
                        relativeUri,
                        persona,
                        jsonBody,
                        statusCode,
                        Truncate(responseBody, 200),
                        chainLabel);

                    StepExecutionResult stepResult = new(
                        record,
                        responseBody,
                        locationHeader,
                        SkippedUnsupported: false,
                        ProbeId: probeId,
                        HitVirtualGrpc: hitVirtualGrpc,
                        TriggeredOutboundBlock: triggeredOutboundBlock,
                        VirtualGrpcCalls: virtualGrpcCalls,
                        CorrelationId: correlationId,
                        ContentType: contentType,
                        PeerCalls: peerCalls,
                        AppliedAuthorizationHeader: appliedAuthHeader,
                        AppliedTenantHeader: appliedTenantHeader,
                        LocalSqlWriteEvents: localSqlWriteEvents,
                        EndpointId: endpoint.EndpointId,
                        LocalSqlReadTables: localSqlReadTables,
                        ReverifiedOn401: reverifiedOn401,
                        LocalSqlHasTenantPredicate: localSqlSummary.HasTenantPredicate,
                        LocalSqlWriteTables: localSqlWriteTables,
                        LocalSqlReadCount: localSqlSummary.ReadCount,
                        LocalSqlWriteCount: localSqlSummary.WriteCount,
                        LocalSqlHasTenantInsert: localSqlSummary.HasTenantInsert,
                        LocalSqlWhereParameterValues: localSqlSummary.WhereParameterValues,
                        LocalSqlInsertParameterValues: localSqlSummary.InsertParameterValues,
                        IsTransientRejection: isTransientFinal,
                        TransientRetryCount: attempt);

                    // H4: Promote any non-owner authenticated persona to operational live upon observing any clean HTTP 2xx.
                    if (stepResult.IsSuccess
                        && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(responseBody)
                        && persona != SecurityPersonaDescriptor.Anonymous
                        && persona != SecurityPersonaDescriptor.AuthorizedOwner
                        && envelopeOverride is null
                        && string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride)
                        && !state.IsPersonaOperational(persona))
                    {
                        state.RecordPersonaPreflightSuccess(
                            persona,
                            endpoint,
                            relativeUri,
                            probeBodyFactory: null,
                            observedStatusCode: statusCode);
                    }

                    return stepResult;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is TaskCanceledException or TimeoutException or HttpRequestException)
                {
                    int transientStatus = ex is HttpRequestException
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status408RequestTimeout;

                    if (attempt < MaxTransientRetries)
                    {
                        int delayMs = ComputeTransientRetryDelayMs(transientStatus, headers: null, attempt);
                        state.Logger.LogDebug(
                            ex,
                            "[CombinatorialFlowMatrixRunner] Transient transport failure ({ExceptionType}) on '{ChainLabel}' ({Method} {Uri}) as {Persona}; retrying attempt {NextAttempt}/{MaxRetries} after {DelayMs}ms: {Message}",
                            ex.GetType().Name,
                            chainLabel,
                            method.Method,
                            relativeUri,
                            persona,
                            attempt + 1,
                            MaxTransientRetries,
                            delayMs,
                            ex.Message);
                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    state.Logger.LogWarning(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Step '{ChainLabel}' exhausted transient transport retries for {Method} {Uri} as {Persona}: {Message}",
                        chainLabel,
                        method.Method,
                        relativeUri,
                        persona,
                        ex.Message);

                    SecurityFlowStepRecord transientRecord = new(
                        stepIndex,
                        method.Method,
                        relativeUri,
                        persona,
                        jsonBody,
                        StatusCode: transientStatus,
                        ResponseExcerpt: Truncate($"Transient({ex.GetType().Name}): {ex.Message}", 200),
                        ChainLabel: chainLabel);

                    return new StepExecutionResult(
                        transientRecord,
                        RuntimeFailureClassifier.CollectExceptionChainText(ex),
                        LocationHeader: null,
                        SkippedUnsupported: false,
                        ProbeId: probeId,
                        CorrelationId: correlationId,
                        AppliedAuthorizationHeader: appliedAuthHeader,
                        AppliedTenantHeader: appliedTenantHeader,
                        EndpointId: endpoint.EndpointId,
                        IsTransientRejection: true);
                }
                catch (Exception ex)
                {
                    bool triggeredOutboundBlock = GetOutboundHttpCount(state.Context.HostContext) > outboundBefore;
                    bool hitVirtualGrpc = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext) > virtualGrpcBefore;
                    IReadOnlyList<Mesh.CapturedGrpcCallRecord> virtualGrpcCalls = hitVirtualGrpc
                        ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(state.Context.HostContext, virtualGrpcBefore)
                        : [];
                    IReadOnlyList<MeshHttpCallRecord> peerCalls = meshHost?.GetCallsByCorrelationId(correlationId) ?? [];
                    ScopedSqlCommandSummary localSqlSummary = ScopedEfSqlAuditListener.SummarizeCommands(localSqlCommands);
                    IReadOnlyList<PeerSqlWriteEventRecord> localSqlWriteEvents = localSqlSummary.WriteEvents ?? [];
                    IReadOnlyList<string> localSqlReadTables = localSqlSummary.ReadTables ?? [];

                    state.Logger.LogWarning(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Step '{ChainLabel}' failed for {Method} {Uri} as {Persona}: {Message}",
                        chainLabel,
                        method.Method,
                        relativeUri,
                        persona,
                        ex.Message);

                    SecurityFlowStepRecord crashRecord = new(
                        stepIndex,
                        method.Method,
                        relativeUri,
                        persona,
                        jsonBody,
                        StatusCode: 500,
                        ResponseExcerpt: Truncate($"Exception({ex.GetType().Name}): {ex.Message}", 200),
                        ChainLabel: chainLabel);

                    return new StepExecutionResult(
                        crashRecord,
                        RuntimeFailureClassifier.CollectExceptionChainText(ex),
                        LocationHeader: null,
                        SkippedUnsupported: false,
                        ProbeId: probeId,
                        HitVirtualGrpc: hitVirtualGrpc,
                        TriggeredOutboundBlock: triggeredOutboundBlock,
                        VirtualGrpcCalls: virtualGrpcCalls,
                        CorrelationId: correlationId,
                        ContentType: null,
                        PeerCalls: peerCalls,
                        AppliedAuthorizationHeader: appliedAuthHeader,
                        AppliedTenantHeader: appliedTenantHeader,
                        LocalSqlWriteEvents: localSqlWriteEvents,
                        EndpointId: endpoint.EndpointId,
                        LocalSqlReadTables: localSqlReadTables);
                }
            }
        }

        // Unreachable fallback (loop always returns on attempt == MaxTransientRetries).
        SecurityFlowStepRecord fallbackRecord = new(
            stepIndex,
            method.Method,
            relativeUri,
            persona,
            jsonBody,
            StatusCode: StatusCodes.Status503ServiceUnavailable,
            ResponseExcerpt: "Transient retry budget exhausted.",
            ChainLabel: chainLabel);
        return new StepExecutionResult(
            fallbackRecord,
            string.Empty,
            LocationHeader: null,
            SkippedUnsupported: false,
            EndpointId: endpoint.EndpointId,
            IsTransientRejection: true);
    }

    private async Task<string?> ResolveCreatedEntityIdAsync(
        ResourceFamilyGroup family,
        SecurityPersonaDescriptor ownerPersona,
        StepExecutionResult createResult,
        string? createRequestBody,
        IReadOnlyList<string> preKnownIds,
        HashSet<string>? beforeTableKeys,
        SimulationExecutionState state,
        CancellationToken cancellationToken,
        string? preferredProperty = null,
        bool createdWithoutUniqueTag = false)
    {
        // X4: Always record substantive INSERT tables observed during producer POST so subsequent
        // snapshots and PK diffs resolve renamed routes (e.g. /bookings -> Orders) without guessing.
        RecordObservedInsertTablesFromStep(createResult, family, state);

        string? directId = ExtractResourceId(
            state.ValuePool,
            family.ResourceFamily,
            ownerPersona,
            createResult,
            preferredProperty,
            isCreatedOrSeeded: true);

        if (!string.IsNullOrWhiteSpace(directId))
        {
            if (createdWithoutUniqueTag)
            {
                state.MarkEntityCreatedWithoutUniqueTag(directId);
            }
            else if (ownerPersona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                state.RecordVictimExclusiveFieldValuesFromBody(directId, createRequestBody);
            }

            if (ownerPersona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                await EnsureOwnerCreatedBaselineCachedAsync(
                        state,
                        family.ResourceFamily,
                        family,
                        directId,
                        createResult,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            state.RecordPersonaOwnEntityValues(ownerPersona, directId, createRequestBody, createResult.ResponseBody);
            return directId;
        }

        string? fallbackId = await ResolveCreatedEntityIdFallbackAsync(
                family,
                ownerPersona,
                createResult,
                createRequestBody,
                preKnownIds,
                beforeTableKeys,
                state,
                cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(fallbackId))
        {
            if (createdWithoutUniqueTag)
            {
                state.MarkEntityCreatedWithoutUniqueTag(fallbackId);
            }
            else if (ownerPersona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                state.RecordVictimExclusiveFieldValuesFromBody(fallbackId, createRequestBody);
            }

            if (ownerPersona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                await EnsureOwnerCreatedBaselineCachedAsync(
                        state,
                        family.ResourceFamily,
                        family,
                        fallbackId,
                        createResult,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            state.RecordPersonaOwnEntityValues(ownerPersona, fallbackId, createRequestBody, createResult.ResponseBody);
        }

        return fallbackId;
    }

    /// <summary>
    /// W2 / X4 / R1 Producer-without-ID fallback: when a Producer returns HTTP 2xx success with a boolean/ack envelope
    /// (never falling back to wrapper envelope root <c>id</c> or pre-existing rows), resolves the newly inserted entity ID via:
    /// (1) actual substantive <c>INSERT</c> SQL events (local EF/ADO.NET + peer mesh calls) verified against exact observed table,
    ///     creator identity, and sent body fields (independent of route vs table naming),
    /// (2) before/after primary-key diff (<c>afterKeys - beforeKeys</c>) on the observed/matching resource-family table,
    ///     verified against creator identity and sent fields,
    /// (3) sibling collection <c>Reader</c> ONLY when no relational DB table was observable (in-memory stores),
    ///     matching unique sent fields or genuinely new items (never <c>lastId</c>).
    /// Preserves W2 strictly: if no <c>INSERT</c> occurred and PK diff is empty, returns <see langword="null"/>.
    /// </summary>
    private async Task<string?> ResolveCreatedEntityIdFallbackAsync(
        ResourceFamilyGroup family,
        SecurityPersonaDescriptor ownerPersona,
        StepExecutionResult createResult,
        string? createRequestBody,
        IReadOnlyList<string> preKnownIds,
        HashSet<string>? beforeTableKeys,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        HashSet<string> knownSet = new(preKnownIds, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> sentMatchFields = ExtractMatchableRequestFields(createRequestBody);
        List<PeerSqlWriteEventRecord> insertEvents = CollectInsertWriteEvents(
            createResult.PeerCalls,
            createResult.LocalSqlWriteEvents);
        List<string> observedInsertTables = insertEvents
            .Select(static e => e.TableName)
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        IReadOnlyCollection<string>? observedSqlTables = state.MergeObservedTables(family, createResult);
        string? creatorUserId = ExtractCallerUserIdFromAuthHeader(createResult.AppliedAuthorizationHeader);
        string? creatorTenantId = !string.IsNullOrWhiteSpace(createResult.AppliedTenantHeader)
            ? createResult.AppliedTenantHeader
            : ExtractJwtClaimValue(createResult.AppliedAuthorizationHeader, "tenant_id")
                ?? ExtractJwtClaimValue(createResult.AppliedAuthorizationHeader, "tenantId");

        // Fallback 0 (X4 Step A): Instant verified lookup from actual substantive INSERT events
        // (both local ScopedEfSqlAuditListener and PeerSqlWriteEvents) using exact observed table name.
        foreach (PeerSqlWriteEventRecord insertEv in insertEvents)
        {
            if (insertEv.ReferencedIds is null || insertEv.ReferencedIds.Count == 0 || string.IsNullOrWhiteSpace(insertEv.TableName))
            {
                continue;
            }

            string normalizedObservedTable = NormalizeResourceKey(insertEv.TableName);
            string? bestFieldMatchedId = null;
            string? firstCreatorVerifiedId = null;

            foreach (string candidateId in insertEv.ReferencedIds)
            {
                if (string.IsNullOrWhiteSpace(candidateId)
                    || knownSet.Contains(candidateId)
                    || (beforeTableKeys is not null && beforeTableKeys.Contains(candidateId)))
                {
                    continue;
                }

                FlowEntityRowSnapshot snap = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        candidateId,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: [insertEv.TableName],
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                if (!snap.Found
                    || !string.Equals(NormalizeResourceKey(snap.TableName ?? string.Empty), normalizedObservedTable, StringComparison.OrdinalIgnoreCase)
                    || !SnapshotMatchesCreator(snap, creatorUserId, creatorTenantId))
                {
                    continue;
                }

                firstCreatorVerifiedId ??= candidateId;
                if (sentMatchFields.Count > 0 && SnapshotMatchesSentFields(snap, sentMatchFields))
                {
                    bestFieldMatchedId = candidateId;
                    break;
                }
            }

            string? resolvedFromInsert = bestFieldMatchedId ?? firstCreatorVerifiedId;
            if (!string.IsNullOrWhiteSpace(resolvedFromInsert))
            {
                state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", resolvedFromInsert, isCreatedOrSeeded: true);
                return resolvedFromInsert;
            }
        }

        // Fallback 0b: Peer SQL INSERT referenced IDs when peer telemetry populated PeerSqlInsertReferencedIds without WriteEvents.
        foreach (MeshHttpCallRecord call in createResult.PeerCalls)
        {
            if (call.PeerSqlInsertReferencedIds is null || call.PeerSqlInsertReferencedIds.Count == 0)
            {
                continue;
            }

            foreach (string candidateId in call.PeerSqlInsertReferencedIds)
            {
                if (string.IsNullOrWhiteSpace(candidateId)
                    || knownSet.Contains(candidateId)
                    || (beforeTableKeys is not null && beforeTableKeys.Contains(candidateId)))
                {
                    continue;
                }

                FlowEntityRowSnapshot snap = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        candidateId,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: observedSqlTables,
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                bool tableMatches = (observedSqlTables is { Count: > 0 }
                        && !string.IsNullOrWhiteSpace(snap.TableName)
                        && observedSqlTables.Any(t => string.Equals(NormalizeResourceKey(t), NormalizeResourceKey(snap.TableName), StringComparison.OrdinalIgnoreCase)))
                    || SnapshotMatchesFamily(snap, family);

                if (snap.Found
                    && tableMatches
                    && SnapshotMatchesCreator(snap, creatorUserId, creatorTenantId))
                {
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", candidateId, isCreatedOrSeeded: true);
                    return candidateId;
                }
            }
        }

        // Fallback 1 (W2 + X4 Step B): Before/After primary-key diff on the observed/matching relational DB table.
        if (beforeTableKeys is not null)
        {
            HashSet<string>? afterTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, createResult.EndpointId))
                .ConfigureAwait(false);

            if (afterTableKeys is not null)
            {
                List<string> newKeys = afterTableKeys
                    .Where(k => !beforeTableKeys.Contains(k) && !knownSet.Contains(k))
                    .ToList();

                if (newKeys.Count == 0)
                {
                    // Table is directly observable and ZERO new rows were inserted (e.g., async queue not persisted yet).
                    return null;
                }

                string? bestFieldMatchedKey = null;
                string? firstCreatorVerifiedKey = null;

                foreach (string newKey in newKeys)
                {
                    FlowEntityRowSnapshot snap = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            newKey,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: observedSqlTables,
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    if (!snap.Found || !SnapshotMatchesCreator(snap, creatorUserId, creatorTenantId))
                    {
                        continue;
                    }

                    firstCreatorVerifiedKey ??= newKey;
                    if (sentMatchFields.Count > 0 && SnapshotMatchesSentFields(snap, sentMatchFields))
                    {
                        bestFieldMatchedKey = newKey;
                        break;
                    }
                }

                string? diffResolvedId = bestFieldMatchedKey ?? firstCreatorVerifiedKey;
                if (!string.IsNullOrWhiteSpace(diffResolvedId))
                {
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", diffResolvedId, isCreatedOrSeeded: true);
                    return diffResolvedId;
                }

                return null;
            }
        }
        else if (observedInsertTables.Count > 0)
        {
            // First-ever POST on a renamed route where DB generated an auto-increment PK (not present in INSERT params)
            // and beforeTableKeys was null prior to caching observedInsertTables. Only accept a strict unique verified match.
            HashSet<string>? afterInsertTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: observedInsertTables)
                .ConfigureAwait(false);

            if (afterInsertTableKeys is not null)
            {
                List<string> unknownKeys = afterInsertTableKeys
                    .Where(k => !knownSet.Contains(k))
                    .ToList();

                if (unknownKeys.Count == 1)
                {
                    string onlyKey = unknownKeys[0];
                    FlowEntityRowSnapshot snap = await FlowDataStateOracle
                        .CaptureEntityRowSnapshotAsync(
                            state.Context.HostContext.Services,
                            onlyKey,
                            family.ResourceFamily,
                            state.Logger,
                            cancellationToken,
                            observedSqlTables: observedInsertTables,
                            explicitTableMappings: state.ResourceTableMappings)
                        .ConfigureAwait(false);

                    if (snap.Found && SnapshotMatchesCreator(snap, creatorUserId, creatorTenantId))
                    {
                        state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", onlyKey, isCreatedOrSeeded: true);
                        return onlyKey;
                    }
                }
                else if (unknownKeys.Count > 1 && sentMatchFields.Count > 0)
                {
                    List<string> verifiedFieldMatches = [];
                    foreach (string candidateKey in unknownKeys)
                    {
                        FlowEntityRowSnapshot snap = await FlowDataStateOracle
                            .CaptureEntityRowSnapshotAsync(
                                state.Context.HostContext.Services,
                                candidateKey,
                                family.ResourceFamily,
                                state.Logger,
                                cancellationToken,
                                observedSqlTables: observedInsertTables,
                                explicitTableMappings: state.ResourceTableMappings)
                            .ConfigureAwait(false);

                        if (snap.Found
                            && SnapshotMatchesCreator(snap, creatorUserId, creatorTenantId)
                            && SnapshotMatchesSentFields(snap, sentMatchFields))
                        {
                            verifiedFieldMatches.Add(candidateKey);
                            if (verifiedFieldMatches.Count > 1)
                            {
                                break;
                            }
                        }
                    }

                    if (verifiedFieldMatches.Count == 1)
                    {
                        state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", verifiedFieldMatches[0], isCreatedOrSeeded: true);
                        return verifiedFieldMatches[0];
                    }
                }

                // Relational table was observed via INSERT; do not fall through to collection Reader guessing.
                return null;
            }
        }

        // Fallback 2: Sibling collection Reader (ONLY for non-EF/in-memory hosts where DB PK diff was unavailable).
        ClassifiedEndpointNode? collectionReader = family.Readers.FirstOrDefault(
            static r => !HasRoutePlaceholder(r.Endpoint));
        if (collectionReader is not null && state.HasBudget(1))
        {
            string listUrl = MaterializeRoute(collectionReader.Endpoint, resourceId: null);
            StepExecutionResult listResult = await SendStepAsync(
                    state,
                    collectionReader.Endpoint,
                    listUrl,
                    ownerPersona,
                    jsonBody: null,
                    stepIndex: 0,
                    chainLabel: "ResolveCreatedIdFallbackList",
                    cancellationToken)
                .ConfigureAwait(false);

            if (listResult.IsSuccess && !string.IsNullOrWhiteSpace(listResult.ResponseBody))
            {
                string? matchedFromList = FindCreatedIdInCollectionResponse(
                    listResult.ResponseBody,
                    family.SingularName,
                    sentMatchFields,
                    knownSet,
                    state.Logger);

                if (!string.IsNullOrWhiteSpace(matchedFromList))
                {
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", matchedFromList, isCreatedOrSeeded: true);
                    return matchedFromList;
                }
            }
        }

        return null;
    }

    private async Task<(string? EntityId, StepExecutionResult? SetupStep, ClassifiedEndpointNode? SetupEndpoint, string? FailureReason)> AcquireEntityForPersonaAsync(
        ResourceFamilyGroup family,
        SecurityPersonaDescriptor persona,
        SimulationExecutionState state,
        CancellationToken cancellationToken,
        bool forceFreshCreate = false)
    {
        bool producerSucceededWithoutId = false;
        StepExecutionResult? lastCreateResult = null;
        ClassifiedEndpointNode? lastProducer = null;

        ClassifiedEndpointNode? fallbackProducer = family.Producers.Count > 0
            ? SelectPrimaryProducer(family)
            : family.Endpoints.FirstOrDefault(static e =>
                string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && !HasRoutePlaceholder(e.Endpoint)
                && !IsRevokeOrLogoutEndpoint(e));

        if (fallbackProducer is not null && state.HasBudget(1))
        {
            ClassifiedEndpointNode producer = fallbackProducer;
            lastProducer = producer;
            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, persona);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, producer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null, state: state);
            (StepExecutionResult createResult, string? createBody, ProducerTagMode createTagMode) =
                await SendProducerCreateWithTagFallbackAsync(
                        state,
                        producer.Endpoint,
                        createUrl,
                        persona,
                        stepIndex: 0,
                        chainLabel: $"SetupCreate:{persona}",
                        cancellationToken,
                        uniqueSuffix: state.NextDeterministicHex(8))
                    .ConfigureAwait(false);
            lastCreateResult = createResult;

            if (createResult.IsSuccess)
            {
                string? createdId = await ResolveCreatedEntityIdAsync(
                        family,
                        persona,
                        createResult,
                        createBody,
                        preKnownIds,
                        beforeTableKeys,
                        state,
                        cancellationToken,
                        createdWithoutUniqueTag: createTagMode == ProducerTagMode.Untagged)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(createdId))
                {
                    return (createdId, createResult, producer, null);
                }

                producerSucceededWithoutId = true;
            }
        }

        if (forceFreshCreate)
        {
            return (null, lastCreateResult, lastProducer, producerSucceededWithoutId ? "EntityIdUnresolved" : "CreateSetupFailed");
        }

        string? pooled = state.ValuePool.GetLatestOwnedId(family.ResourceFamily, persona);
        if (!string.IsNullOrWhiteSpace(pooled))
        {
            return (pooled, null, null, null);
        }

        // Try collection reader as this persona if no pooled ID yet (skip when producer already returned
        // success without inserting a DB row so we never harvest an unrelated pre-existing entity).
        if (!producerSucceededWithoutId)
        {
            ClassifiedEndpointNode? collectionReader = family.Readers.FirstOrDefault(static r => !HasRoutePlaceholder(r.Endpoint));
            if (collectionReader is not null && state.HasBudget(1))
            {
                string listUrl = MaterializeRoute(collectionReader.Endpoint, resourceId: null);
                StepExecutionResult listResult = await SendStepAsync(
                        state,
                        collectionReader.Endpoint,
                        listUrl,
                        persona,
                        jsonBody: null,
                        stepIndex: 0,
                        chainLabel: $"SetupList:{persona}",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (listResult.IsSuccess)
                {
                    string? extracted = ExtractResourceId(state.ValuePool, family.ResourceFamily, persona, listResult);
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        state.RecordPersonaOwnEntityValues(persona, extracted, requestJsonBody: null, listResult.ResponseBody);
                        return (extracted, listResult, collectionReader, null);
                    }
                }
            }
        }

        return (null, lastCreateResult, lastProducer, producerSucceededWithoutId ? "EntityIdUnresolved" : null);
    }

    // =========================================================================
    // Warmup & Seed Loading (R1 + SimulationPropertyKeys)
    // =========================================================================
    private async Task WarmupResourceValuePoolAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        // 1. Seed from SecurityScenarioContext.SeededEntityIds.
        foreach ((string key, string value) in state.Context.SeededEntityIds)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (string family in ResolveMatchingFamilyKeys(flowGraph, key))
            {
                state.ValuePool.RecordValue(family, SecurityPersonaDescriptor.AuthorizedOwner, "id", value, isCreatedOrSeeded: true);
            }
        }

        // 2. Seed from SimulationPropertyKeys.SeededResourceIds in HostContext.Properties.
        if (state.Context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.SeededResourceIds, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, IReadOnlyList<string>> seededByFamily)
        {
            foreach ((string key, IReadOnlyList<string> ids) in seededByFamily)
            {
                if (string.IsNullOrWhiteSpace(key) || ids is null)
                {
                    continue;
                }

                state.RecordRawSeededResourceIds(key, ids);
                IReadOnlyList<string> matchedFamilies = ResolveMatchingFamilyKeys(flowGraph, key);
                foreach (string id in ids)
                {
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    foreach (string family in matchedFamilies)
                    {
                        state.ValuePool.RecordValue(family, SecurityPersonaDescriptor.AuthorizedOwner, "id", id, isCreatedOrSeeded: true);
                    }
                }
            }
        }

        // 3. Load SimulationPropertyKeys.OwnerBaselinePayloadOverrides if published.
        if (state.Context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselinePayloadOverrides, out object? rawOverrides)
            && rawOverrides is IReadOnlyDictionary<string, string> payloadOverrides)
        {
            foreach ((string endpointId, string json) in payloadOverrides)
            {
                if (!string.IsNullOrWhiteSpace(endpointId) && !string.IsNullOrWhiteSpace(json))
                {
                    state.OwnerBaselinePayloadOverrides[endpointId] = json;
                }
            }
        }

        // 3b (H2): Load proven successful owner baseline samples from SecurityOwnerBaselineTelemetry
        // and seed each sample's EntityId into the exact endpoint's ResourceFamily.
        if (state.Context.HostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry)
            && rawTelemetry is SecurityOwnerBaselineTelemetry baselineTelemetry
            && baselineTelemetry.SuccessfulOwnerBaselines is { Count: > 0 })
        {
            Dictionary<string, ClassifiedEndpointNode> nodesByEndpointId = flowGraph.Nodes
                .GroupBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach ((string endpointId, SecuritySuccessfulOwnerBaselineSample sample) in baselineTelemetry.SuccessfulOwnerBaselines)
            {
                if (sample is null || string.IsNullOrWhiteSpace(endpointId))
                {
                    continue;
                }

                state.SuccessfulOwnerBaselines[endpointId] = sample;

                if (!string.IsNullOrWhiteSpace(sample.EntityId)
                    && nodesByEndpointId.TryGetValue(endpointId, out ClassifiedEndpointNode? node)
                    && !string.IsNullOrWhiteSpace(node.ResourceFamily))
                {
                    state.ValuePool.RecordValue(
                        node.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        "id",
                        sample.EntityId,
                        isCreatedOrSeeded: true);
                }
            }
        }

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);

        // 4. Probe up to 1 collection Reader OR Producer per family to harvest real IDs for subsequent chains.
        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (!state.HasBudget(1))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(state.ValuePool.GetLatestOwnedId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)))
            {
                continue;
            }

            ClassifiedEndpointNode? collectionReader = family.Readers.FirstOrDefault(
                static r => !HasRoutePlaceholder(r.Endpoint));
            if (collectionReader is not null)
            {
                string url = MaterializeRoute(collectionReader.Endpoint, resourceId: null);
                StepExecutionResult readResult = await SendStepAsync(
                        state,
                        collectionReader.Endpoint,
                        url,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        jsonBody: null,
                        stepIndex: 0,
                        chainLabel: "PoolWarmupRead",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (readResult.IsSuccess && !string.IsNullOrWhiteSpace(readResult.ResponseBody))
                {
                    _ = ExtractResourceId(
                        state.ValuePool,
                        family.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        readResult,
                        isCreatedOrSeeded: false);
                }
            }

            if (!string.IsNullOrWhiteSpace(state.ValuePool.GetLatestOwnedId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner))
                || !state.HasBudget(1))
            {
                continue;
            }

            ClassifiedEndpointNode? rootProducer = family.Producers.FirstOrDefault(
                static p => !HasRoutePlaceholder(p.Endpoint) && !IsUpsertRoute(p.Endpoint))
                ?? family.Producers.FirstOrDefault(static p => !HasRoutePlaceholder(p.Endpoint));

            if (rootProducer is not null)
            {
                IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
                HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                        state.Context.HostContext.Services,
                        family,
                        state.ResourceTableMappings,
                        state.Logger,
                        cancellationToken,
                        observedTables: state.GetObservedTablesForFamily(family, rootProducer.Endpoint.EndpointId))
                    .ConfigureAwait(false);
                string produceUrl = MaterializeRoute(rootProducer.Endpoint, resourceId: null);
                (StepExecutionResult produceResult, string? produceBody, ProducerTagMode produceTagMode) =
                    await SendProducerCreateWithTagFallbackAsync(
                            state,
                            rootProducer.Endpoint,
                            produceUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            stepIndex: 0,
                            chainLabel: "PoolWarmupProduce",
                            cancellationToken)
                        .ConfigureAwait(false);

                if (produceResult.IsSuccess)
                {
                    _ = await ResolveCreatedEntityIdAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            produceResult,
                            produceBody,
                            preKnownIds,
                            beforeTableKeys,
                            state,
                            cancellationToken,
                            createdWithoutUniqueTag: produceTagMode == ProducerTagMode.Untagged)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    // =========================================================================
    // Payload Synthesis & Inspection Helpers (100% Generic)
    // =========================================================================
    private static readonly HashSet<string> NonFreeStringPropertyKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "email",
        "mail",
        "url",
        "uri",
        "href",
        "link",
        "phone",
        "mobile",
        "tel",
        "date",
        "time",
        "timestamp",
        "status",
        "state",
        "type",
        "kind",
        "role",
        "roles",
        "tenant",
        "currency",
        "country",
        "locale",
        "language",
        "lang",
        "mime",
        "contenttype",
        "ipaddress",
        "host",
        "port",
        "password",
        "token",
        "secret",
        "hash",
        "version",
        "method",
        "guid",
        "uuid"
    };

    private static bool IsConstrainedOrFormattedStringField(
        string propertyName,
        string? currentValue,
        MFieldConstraintDescriptor? fieldConstraint,
        EndpointBranchSeedCorpus? corpus)
    {
        if (fieldConstraint is not null)
        {
            if (fieldConstraint.IsEmail || !string.IsNullOrWhiteSpace(fieldConstraint.RegexPattern))
            {
                return true;
            }
        }

        string normName = NormalizeFieldIdentifier(propertyName);
        if (string.IsNullOrEmpty(normName)
            || string.Equals(normName, "id", StringComparison.OrdinalIgnoreCase)
            || normName.EndsWith("id", StringComparison.OrdinalIgnoreCase)
            || normName.EndsWith("guid", StringComparison.OrdinalIgnoreCase)
            || normName.EndsWith("uuid", StringComparison.OrdinalIgnoreCase)
            || normName.EndsWith("at", StringComparison.OrdinalIgnoreCase)
            || NonFreeStringPropertyKeywords.Contains(normName))
        {
            return true;
        }

        foreach (string kw in NonFreeStringPropertyKeywords)
        {
            if (kw.Length >= 4 && normName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(FindMatchingParsedEnumValue(propertyName, corpus)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(currentValue))
        {
            string trimmed = currentValue.Trim();
            if (Guid.TryParse(trimmed, out _)
                || trimmed.Contains('@', StringComparison.Ordinal)
                || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
                || trimmed.All(char.IsDigit)
                || trimmed.Contains("msec-", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("<img", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("<scr", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("{{", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ApplyUniqueTagWithLengthBounds(
        string baseValue,
        string uniqueTag,
        int? minLength,
        int? maxLength)
    {
        string cleanTag = new(uniqueTag.Where(static c => char.IsLetterOrDigit(c)).ToArray());
        if (string.IsNullOrEmpty(cleanTag))
        {
            return baseValue;
        }

        if (cleanTag.Length > 10)
        {
            cleanTag = cleanTag[^10..];
        }

        int effectiveMin = Math.Max(minLength ?? 1, 1);
        int effectiveMax = maxLength is > 0 ? maxLength.Value : int.MaxValue;
        if (effectiveMax < effectiveMin)
        {
            return baseValue;
        }

        if (effectiveMax < 4)
        {
            return baseValue;
        }

        if (baseValue.Contains(cleanTag, StringComparison.OrdinalIgnoreCase))
        {
            return baseValue;
        }

        if (baseValue.Length + 1 + cleanTag.Length <= effectiveMax)
        {
            string combined = $"{baseValue}-{cleanTag}";
            return combined.Length >= effectiveMin ? combined : combined.PadRight(effectiveMin, 'x');
        }

        if (effectiveMax >= cleanTag.Length + 2)
        {
            int prefixLen = effectiveMax - 1 - cleanTag.Length;
            string prefix = baseValue.Length >= prefixLen ? baseValue[..prefixLen] : baseValue;
            string combined = $"{prefix}-{cleanTag}";
            if (combined.Length > effectiveMax)
            {
                combined = combined[..effectiveMax];
            }

            return combined.Length >= effectiveMin ? combined : combined.PadRight(effectiveMin, 'x');
        }

        int tagLen = Math.Clamp(cleanTag.Length, Math.Min(effectiveMin, effectiveMax), effectiveMax);
        string truncatedTag = cleanTag[..Math.Min(cleanTag.Length, tagLen)];
        return truncatedTag.Length >= effectiveMin ? truncatedTag : truncatedTag.PadRight(effectiveMin, 'x');
    }

    private enum ProducerTagMode
    {
        Normal = 0,
        Compact = 1,
        Untagged = 2
    }

    private static bool IsIdScopedReadRequest(
        MApiSecurityEndpointNode endpoint,
        string? requestUrl,
        string? targetEntityId)
    {
        if (HasRoutePlaceholder(endpoint))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(targetEntityId)
            && !string.IsNullOrWhiteSpace(requestUrl)
            && requestUrl.Contains(targetEntityId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string ApplyCompactUniqueTagWithLengthBounds(
        string baseValue,
        string compactTag,
        int? minLength,
        int? maxLength)
    {
        string cleanTag = new(compactTag.Where(static c => char.IsLetterOrDigit(c)).ToArray());
        if (string.IsNullOrEmpty(cleanTag))
        {
            return baseValue;
        }

        if (cleanTag.Length > 5)
        {
            cleanTag = cleanTag[^5..];
        }

        int effectiveMin = Math.Max(minLength ?? 1, 1);
        int effectiveMax = maxLength is > 0 ? maxLength.Value : int.MaxValue;
        if (effectiveMax < effectiveMin)
        {
            return baseValue;
        }

        if (baseValue.Contains(cleanTag, StringComparison.OrdinalIgnoreCase))
        {
            return baseValue;
        }

        // Cap compact tagged strings at <= 8 chars unless an explicit minLength requires longer.
        // Strictly alphanumeric (no hyphen) so validators banning punctuation still retain a unique tag.
        int compactCap = Math.Min(effectiveMax, Math.Max(8, effectiveMin));
        if (compactCap <= cleanTag.Length)
        {
            int tagLen = Math.Clamp(cleanTag.Length, Math.Min(effectiveMin, compactCap), compactCap);
            string truncated = cleanTag[..Math.Min(cleanTag.Length, tagLen)];
            return truncated.Length >= effectiveMin ? truncated : truncated.PadRight(effectiveMin, 'x');
        }

        int desiredLen = Math.Clamp(Math.Max(effectiveMin, cleanTag.Length), cleanTag.Length, compactCap);
        int prefixLen = desiredLen - cleanTag.Length;
        if (prefixLen <= 0)
        {
            return cleanTag;
        }

        string cleanBase = new(baseValue.Where(static c => char.IsLetterOrDigit(c)).ToArray());
        string prefix = cleanBase.Length >= prefixLen
            ? cleanBase[..prefixLen]
            : (string.IsNullOrEmpty(cleanBase) ? "v" : cleanBase).PadRight(prefixLen, 'x');
        string combined = $"{prefix}{cleanTag}";
        if (combined.Length > compactCap)
        {
            combined = combined[..compactCap];
        }

        return combined.Length >= effectiveMin ? combined : combined.PadRight(effectiveMin, 'x');
    }

    private string? BuildProducerBodyForTagMode(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds,
        SimulationExecutionState state,
        ProducerTagMode tagMode,
        string? uniqueSuffix,
        SecurityPersonaDescriptor? persona)
    {
        return tagMode switch
        {
            ProducerTagMode.Compact => BuildProducerBodyJson(
                endpoint,
                branchSeeds,
                state,
                uniqueSuffix: null,
                persona: persona,
                compactTag: true,
                disableUniqueTag: false),
            ProducerTagMode.Untagged => BuildProducerBodyJson(
                endpoint,
                branchSeeds,
                state,
                uniqueSuffix: null,
                persona: persona,
                compactTag: false,
                disableUniqueTag: true),
            _ => BuildProducerBodyJson(
                endpoint,
                branchSeeds,
                state,
                uniqueSuffix: uniqueSuffix,
                persona: persona,
                compactTag: false,
                disableUniqueTag: false)
        };
    }

    private async Task<(StepExecutionResult Result, string? RequestBody, ProducerTagMode UsedMode)>
        SendProducerCreateWithTagFallbackAsync(
            SimulationExecutionState state,
            MApiSecurityEndpointNode producerEndpoint,
            string requestUrl,
            SecurityPersonaDescriptor persona,
            int stepIndex,
            string chainLabel,
            CancellationToken cancellationToken,
            string? uniqueSuffix = null,
            bool isOperationalProbe = false)
    {
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);
        ProducerTagMode currentMode = state.GetProducerTagMode(producerEndpoint.EndpointId);

        string? body = BuildProducerBodyForTagMode(
            producerEndpoint,
            branchSeeds,
            state,
            currentMode,
            uniqueSuffix,
            persona);

        StepExecutionResult result = await SendStepAsync(
                state,
                producerEndpoint,
                requestUrl,
                persona,
                body,
                stepIndex,
                chainLabel,
                cancellationToken,
                isOperationalProbe: isOperationalProbe)
            .ConfigureAwait(false);

        if (result.IsSuccess)
        {
            state.SetProducerTagMode(producerEndpoint.EndpointId, currentMode);
            return (result, body, currentMode);
        }

        // Step down Normal -> Compact -> Untagged on non-auth, non-transient rejections (e.g., hidden length/format validation).
        while (!result.IsSuccess
            && !result.SkippedUnsupported
            && result.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
            && !result.IsTransientRejection
            && !FlowDataStateOracle.IsTransientRejectionStatus(result.StatusCode)
            && result.StatusCode < 500
            && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(result.ResponseBody)
            && currentMode < ProducerTagMode.Untagged
            && state.HasBudget(1))
        {
            currentMode = (ProducerTagMode)((int)currentMode + 1);
            string? nextBody = BuildProducerBodyForTagMode(
                producerEndpoint,
                branchSeeds,
                state,
                currentMode,
                uniqueSuffix,
                persona);

            if (string.Equals(nextBody, body, StringComparison.Ordinal))
            {
                continue;
            }

            body = nextBody;
            result = await SendStepAsync(
                    state,
                    producerEndpoint,
                    requestUrl,
                    persona,
                    body,
                    stepIndex,
                    chainLabel,
                    cancellationToken,
                    isOperationalProbe: isOperationalProbe)
                .ConfigureAwait(false);

            if (result.IsSuccess)
            {
                state.SetProducerTagMode(producerEndpoint.EndpointId, currentMode);
                return (result, body, currentMode);
            }
        }

        return (result, body, currentMode);
    }

    private string? BuildProducerBodyJson(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = null,
        SimulationExecutionState? state = null,
        string? uniqueSuffix = null,
        SecurityPersonaDescriptor? persona = null,
        bool compactTag = false,
        bool disableUniqueTag = false)
    {
        if (state is not null
            && state.OwnerBaselinePayloadOverrides.TryGetValue(endpoint.EndpointId, out string? overrideJson)
            && !string.IsNullOrWhiteSpace(overrideJson))
        {
            return overrideJson;
        }

        JsonObject? baseline = _boundaryExtractor.BuildBaselinePayload(endpoint);
        if (baseline is null && !RequiresRequestBody(endpoint))
        {
            return null;
        }

        baseline ??= new JsonObject();

        EndpointBranchSeedCorpus? corpus = branchSeeds is not null
            && branchSeeds.TryGetValue(endpoint.EndpointId, out EndpointBranchSeedCorpus? found)
                ? found
                : null;

        string? effectiveTag = disableUniqueTag
            ? null
            : compactTag
                ? (state?.NextCompactCreationTag(persona) ?? "v1c1a")
                : !string.IsNullOrWhiteSpace(uniqueSuffix)
                    ? uniqueSuffix.Trim()
                    : state?.NextCreationTag(persona);

        bool trackOwnerTaggedValues = state is not null
            && persona == SecurityPersonaDescriptor.AuthorizedOwner
            && !disableUniqueTag
            && !string.IsNullOrWhiteSpace(effectiveTag);
        if (trackOwnerTaggedValues && state is not null && !string.IsNullOrWhiteSpace(effectiveTag))
        {
            state.RecordIssuedOwnerCreationTag(effectiveTag);
        }

        Dictionary<string, MFieldConstraintDescriptor> constraintsByKey = new(StringComparer.OrdinalIgnoreCase);
        foreach (MFieldConstraintDescriptor fc in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(fc.FieldPath);
            if (!string.IsNullOrWhiteSpace(leaf) && !constraintsByKey.ContainsKey(leaf))
            {
                constraintsByKey[leaf] = fc;
            }
        }

        Dictionary<string, int> dbMaxLengthByKey = new(StringComparer.OrdinalIgnoreCase);
        foreach (MDbColumnConstraintDescriptor dbCol in endpoint.ValidationAndStorage.DbColumnConstraints)
        {
            if (dbCol.MaxLength is > 0)
            {
                if (!string.IsNullOrWhiteSpace(dbCol.PropertyName) && !dbMaxLengthByKey.ContainsKey(dbCol.PropertyName))
                {
                    dbMaxLengthByKey[dbCol.PropertyName] = dbCol.MaxLength.Value;
                }

                if (!string.IsNullOrWhiteSpace(dbCol.ColumnName) && !dbMaxLengthByKey.ContainsKey(dbCol.ColumnName))
                {
                    dbMaxLengthByKey[dbCol.ColumnName] = dbCol.MaxLength.Value;
                }
            }
        }

        int? ResolveEffectiveMaxLength(string propName, MFieldConstraintDescriptor? fc)
        {
            int? maxLen = fc?.MaxLength;
            if (dbMaxLengthByKey.TryGetValue(propName, out int dbMax))
            {
                maxLen = maxLen.HasValue ? Math.Min(maxLen.Value, dbMax) : dbMax;
            }

            return maxLen;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);

            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    string jsonKey = ToCamelCase(prop.Name);
                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    constraintsByKey.TryGetValue(prop.Name, out MFieldConstraintDescriptor? fc);

                    if (unwrapped == typeof(string))
                    {
                        string? matchedEnumValue = FindMatchingParsedEnumValue(prop.Name, corpus);
                        if (!string.IsNullOrWhiteSpace(matchedEnumValue))
                        {
                            baseline[jsonKey] = matchedEnumValue;
                        }
                        else if (!baseline.ContainsKey(jsonKey))
                        {
                            if (prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
                            {
                                baseline[jsonKey] = "11111111-1111-1111-1111-111111111111";
                            }
                            else
                            {
                                string rawVal = disableUniqueTag ? "ValidSample" : $"valid-sample-{jsonKey}";
                                if (!string.IsNullOrWhiteSpace(effectiveTag)
                                    && !IsConstrainedOrFormattedStringField(prop.Name, rawVal, fc, corpus))
                                {
                                    int? effMax = ResolveEffectiveMaxLength(prop.Name, fc);
                                    rawVal = compactTag
                                        ? ApplyCompactUniqueTagWithLengthBounds(rawVal, effectiveTag, fc?.MinLength, effMax)
                                        : ApplyUniqueTagWithLengthBounds(rawVal, effectiveTag, fc?.MinLength, effMax);
                                    if (trackOwnerTaggedValues && state is not null)
                                    {
                                        state.RecordIssuedOwnerTaggedValue(rawVal);
                                    }
                                }

                                baseline[jsonKey] = rawVal;
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(effectiveTag)
                            && baseline[jsonKey] is JsonValue existingJv
                            && existingJv.TryGetValue<string>(out string? existingStr)
                            && !string.IsNullOrWhiteSpace(existingStr)
                            && !IsConstrainedOrFormattedStringField(prop.Name, existingStr, fc, corpus))
                        {
                            int? effMax = ResolveEffectiveMaxLength(prop.Name, fc);
                            string taggedExisting = compactTag
                                ? ApplyCompactUniqueTagWithLengthBounds(existingStr, effectiveTag, fc?.MinLength, effMax)
                                : ApplyUniqueTagWithLengthBounds(existingStr, effectiveTag, fc?.MinLength, effMax);
                            if (trackOwnerTaggedValues && state is not null)
                            {
                                state.RecordIssuedOwnerTaggedValue(taggedExisting);
                            }

                            baseline[jsonKey] = taggedExisting;
                        }
                    }
                    else if (!baseline.ContainsKey(jsonKey))
                    {
                        if (unwrapped.IsEnum)
                        {
                            string[] names = Enum.GetNames(unwrapped);
                            if (names.Length > 0)
                            {
                                baseline[jsonKey] = names[^1];
                            }
                        }
                        else if (unwrapped == typeof(int) || unwrapped == typeof(long) || unwrapped == typeof(decimal) || unwrapped == typeof(double))
                        {
                            baseline[jsonKey] = 100;
                        }
                        else if (unwrapped == typeof(bool))
                        {
                            baseline[jsonKey] = true;
                        }
                    }
                }
            }
        }

        // Also tag any unconstrained top-level string fields synthesized purely from FieldConstraints when DTO CLR type was unavailable.
        if (!string.IsNullOrWhiteSpace(effectiveTag))
        {
            foreach (KeyValuePair<string, JsonNode?> kv in baseline.ToList())
            {
                if (kv.Value is JsonValue jv
                    && jv.TryGetValue<string>(out string? strVal)
                    && !string.IsNullOrWhiteSpace(strVal))
                {
                    constraintsByKey.TryGetValue(kv.Key, out MFieldConstraintDescriptor? fc);
                    if (!IsConstrainedOrFormattedStringField(kv.Key, strVal, fc, corpus))
                    {
                        int? effMax = ResolveEffectiveMaxLength(kv.Key, fc);
                        string taggedStr = compactTag
                            ? ApplyCompactUniqueTagWithLengthBounds(strVal, effectiveTag, fc?.MinLength, effMax)
                            : ApplyUniqueTagWithLengthBounds(strVal, effectiveTag, fc?.MinLength, effMax);
                        if (trackOwnerTaggedValues && state is not null)
                        {
                            state.RecordIssuedOwnerTaggedValue(taggedStr);
                        }

                        baseline[kv.Key] = taggedStr;
                    }
                }
            }
        }

        return baseline.ToJsonString();
    }

    private (string RequestUrl, string? JsonBody) BuildC8RequestFromBaselineOrSynthetic(
        MApiSecurityEndpointNode endpoint,
        string familySingularName,
        string? targetEntityId,
        bool isFreshEntityId,
        bool isDelete,
        bool isOwnerControl,
        string? uniqueMarker,
        FlowEntityRowSnapshot? beforeSnapshot,
        SimulationExecutionState state)
    {
        bool hasBaselineSample = state.TryGetSuccessfulOwnerBaseline(
            endpoint.EndpointId,
            out SecuritySuccessfulOwnerBaselineSample? baselineSample);
        bool hasOverride = state.OwnerBaselinePayloadOverrides.TryGetValue(
            endpoint.EndpointId,
            out string? overrideJson)
            && !string.IsNullOrWhiteSpace(overrideJson);

        string? effectiveEntityId = !string.IsNullOrWhiteSpace(targetEntityId)
            ? targetEntityId
            : baselineSample?.EntityId;

        bool canUseBaselineUri = hasBaselineSample
            && baselineSample is not null
            && !string.IsNullOrWhiteSpace(baselineSample.ResolvedUri)
            && (!isFreshEntityId
                || string.IsNullOrWhiteSpace(effectiveEntityId)
                || string.Equals(effectiveEntityId, baselineSample.EntityId, StringComparison.OrdinalIgnoreCase));

        string requestUrl = canUseBaselineUri && baselineSample is not null
            ? baselineSample.ResolvedUri
            : MaterializeRoute(endpoint, effectiveEntityId, state: state);

        string? provenBodyJson = hasBaselineSample && !string.IsNullOrWhiteSpace(baselineSample?.RequestBodyJson)
            ? baselineSample.RequestBodyJson
            : hasOverride
                ? overrideJson
                : null;

        if (isDelete && !RequiresRequestBody(endpoint) && string.IsNullOrWhiteSpace(provenBodyJson))
        {
            return (requestUrl, null);
        }

        if (!string.IsNullOrWhiteSpace(provenBodyJson))
        {
            try
            {
                JsonNode? parsed = JsonNode.Parse(provenBodyJson);
                if (parsed is JsonObject cloned)
                {
                    bool shouldSubstituteEntityId = !string.IsNullOrWhiteSpace(effectiveEntityId)
                        && (isFreshEntityId
                            || !string.Equals(effectiveEntityId, baselineSample?.EntityId, StringComparison.OrdinalIgnoreCase));

                    if (shouldSubstituteEntityId && !string.IsNullOrWhiteSpace(effectiveEntityId))
                    {
                        SubstituteEntityIdInJsonObject(cloned, endpoint, familySingularName, effectiveEntityId);
                    }

                    if (!isOwnerControl && !isDelete)
                    {
                        TryNudgeMutationFieldRespectingConstraints(cloned, endpoint, beforeSnapshot);
                    }

                    return (requestUrl, cloned.ToJsonString());
                }
            }
            catch (JsonException ex)
            {
                state.Logger.LogDebug(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Failed parsing proven baseline JSON for '{EndpointId}'; falling back to synthetic builder: {Message}",
                    endpoint.EndpointId,
                    ex.Message);
            }
        }

        if (isDelete)
        {
            string? deleteBody = RequiresRequestBody(endpoint) && !string.IsNullOrWhiteSpace(effectiveEntityId)
                ? BuildIdBodyJson(endpoint, effectiveEntityId)
                : null;
            return (requestUrl, deleteBody);
        }

        string syntheticBody = BuildPostTransitionMutationBodyJson(
            endpoint,
            effectiveEntityId,
            uniqueMarker: uniqueMarker,
            beforeSnapshot: beforeSnapshot).JsonBody;
        return (requestUrl, syntheticBody);
    }

    private void SubstituteEntityIdInJsonObject(
        JsonObject payload,
        MApiSecurityEndpointNode endpoint,
        string familySingularName,
        string entityId)
    {
        HashSet<string> targetIdKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "id",
            "entityid",
            $"{familySingularName}id"
        };

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            foreach (Match m in RoutePlaceholderRegex.Matches(endpoint.Transport.RouteTemplate))
            {
                string paramName = m.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(paramName)
                    && !string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase))
                {
                    targetIdKeys.Add(NormalizeFieldIdentifier(paramName));
                }
            }
        }

        List<string> matchingKeys = [];
        foreach (KeyValuePair<string, JsonNode?> kv in payload)
        {
            if (targetIdKeys.Contains(NormalizeFieldIdentifier(kv.Key)))
            {
                matchingKeys.Add(kv.Key);
            }
        }

        foreach (string key in matchingKeys)
        {
            payload[key] = ConvertIdForField(endpoint, key, entityId);
        }
    }

    private static void TryNudgeMutationFieldRespectingConstraints(
        JsonObject payload,
        MApiSecurityEndpointNode endpoint,
        FlowEntityRowSnapshot? beforeSnapshot)
    {
        if (beforeSnapshot is not { Found: true } || beforeSnapshot.ColumnValues.Count == 0)
        {
            return;
        }

        Dictionary<string, MFieldConstraintDescriptor> constraintsByNorm = new(StringComparer.OrdinalIgnoreCase);
        foreach (MFieldConstraintDescriptor fc in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(fc.FieldPath);
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                constraintsByNorm.TryAdd(NormalizeFieldIdentifier(leaf), fc);
            }
        }

        // First check if any mutable text/numeric field in payload ALREADY differs from beforeSnapshot.
        List<(string Key, string? CurrentStr, MFieldConstraintDescriptor? Constraint, bool IsNumeric)> equalCandidates = [];
        foreach (KeyValuePair<string, JsonNode?> kv in payload)
        {
            string key = kv.Key;
            string normKey = NormalizeFieldIdentifier(key);
            bool isTextCandidate = TextMutationFieldNames.Contains(key);
            bool isNumCandidate = NumericMutationFieldNames.Contains(key);
            if (!isTextCandidate && !isNumCandidate)
            {
                continue;
            }

            if (kv.Value is not JsonValue jsonVal)
            {
                continue;
            }

            string? currentStr = jsonVal.TryGetValue<string>(out string? s)
                ? s
                : jsonVal.TryGetValue<decimal>(out decimal d)
                    ? d.ToString(CultureInfo.InvariantCulture)
                    : null;
            if (currentStr is null)
            {
                continue;
            }

            bool matchedSnapshotCol = false;
            string? snapshotVal = null;
            foreach ((string colName, string? colVal) in beforeSnapshot.ColumnValues)
            {
                if (string.Equals(NormalizeFieldIdentifier(colName), normKey, StringComparison.OrdinalIgnoreCase))
                {
                    matchedSnapshotCol = true;
                    snapshotVal = colVal;
                    break;
                }
            }

            if (!matchedSnapshotCol)
            {
                continue;
            }

            if (!string.Equals(currentStr.Trim(), (snapshotVal ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                // Baseline payload already differs from stored DB row; no nudge needed.
                return;
            }

            constraintsByNorm.TryGetValue(normKey, out MFieldConstraintDescriptor? fc);
            if (fc is not null && (fc.IsEmail || !string.IsNullOrWhiteSpace(fc.RegexPattern)))
            {
                continue;
            }

            equalCandidates.Add((key, currentStr, fc, isNumCandidate));
        }

        foreach ((string key, string? currentStr, MFieldConstraintDescriptor? fc, bool isNumeric) in equalCandidates)
        {
            if (isNumeric && decimal.TryParse(currentStr, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal num))
            {
                decimal nextNum = num + 1m;
                if (fc is not null && fc.LessThan.HasValue && nextNum >= fc.LessThan.Value)
                {
                    nextNum = num - 1m;
                }
                else if (fc is not null && fc.LessThanOrEqual.HasValue && nextNum > fc.LessThanOrEqual.Value)
                {
                    nextNum = num - 1m;
                }

                if (fc is not null && fc.GreaterThan.HasValue && nextNum <= fc.GreaterThan.Value)
                {
                    continue;
                }

                if (fc is not null && fc.GreaterThanOrEqual.HasValue && nextNum < fc.GreaterThanOrEqual.Value)
                {
                    continue;
                }

                payload[key] = JsonValue.Create(nextNum);
                return;
            }

            if (!isNumeric && !string.IsNullOrEmpty(currentStr))
            {
                int? maxLength = fc?.MaxLength;
                string nudged;
                if (!maxLength.HasValue || currentStr.Length + 2 <= maxLength.Value)
                {
                    nudged = $"{currentStr}-m";
                }
                else
                {
                    char last = currentStr[^1];
                    char replacement = last == 'x' ? 'y' : 'x';
                    nudged = $"{currentStr[..^1]}{replacement}";
                }

                int? minLength = fc?.MinLength;
                if (minLength.HasValue && nudged.Length < minLength.Value)
                {
                    continue;
                }

                payload[key] = JsonValue.Create(nudged);
                return;
            }
        }
    }

    private (string JsonBody, IReadOnlyList<string> MutatedFields) BuildPostTransitionMutationBodyJson(
        MApiSecurityEndpointNode endpoint,
        string? entityId = null,
        string? uniqueMarker = null,
        FlowEntityRowSnapshot? beforeSnapshot = null)
    {
        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        List<string> mutatedFields = [];
        HashSet<string> handledKeys = new(StringComparer.OrdinalIgnoreCase);

        string marker = string.IsNullOrWhiteSpace(uniqueMarker) ? "Modified" : uniqueMarker;

        // 1. Mutate ONLY fields actually declared on FieldConstraints.
        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(field.FieldPath);
            string camelLeaf = ToCamelCase(leaf);
            if (!string.IsNullOrWhiteSpace(entityId) && string.Equals(leaf, "id", StringComparison.OrdinalIgnoreCase))
            {
                SetCamelCaseProperty(payload, field.FieldPath, ConvertIdForField(endpoint, field.FieldPath, entityId));
                handledKeys.Add(camelLeaf);
                continue;
            }

            if (NumericMutationFieldNames.Contains(leaf) && IsNumericType(field.TypeName))
            {
                SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create(ChooseMutatedNumericValue(beforeSnapshot, leaf)));
                mutatedFields.Add(leaf);
                handledKeys.Add(camelLeaf);
            }
            else if (TextMutationFieldNames.Contains(leaf) && IsStringType(field.TypeName))
            {
                SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create(marker));
                mutatedFields.Add(leaf);
                handledKeys.Add(camelLeaf);
            }
        }

        // 2. Also inspect actual DTO properties via reflection (for DTOs without FluentValidation) — NEVER inject undeclared fields.
        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    string camel = ToCamelCase(prop.Name);
                    if (handledKeys.Contains(camel))
                    {
                        continue;
                    }

                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (!string.IsNullOrWhiteSpace(entityId) && string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase))
                    {
                        payload[camel] = ConvertValueForClrType(entityId, unwrapped);
                        handledKeys.Add(camel);
                        continue;
                    }

                    if (NumericMutationFieldNames.Contains(prop.Name) && IsNumericClrType(unwrapped))
                    {
                        payload[camel] = ChooseMutatedNumericValue(beforeSnapshot, prop.Name);
                        mutatedFields.Add(prop.Name);
                        handledKeys.Add(camel);
                    }
                    else if (TextMutationFieldNames.Contains(prop.Name) && unwrapped == typeof(string))
                    {
                        payload[camel] = marker;
                        mutatedFields.Add(prop.Name);
                        handledKeys.Add(camel);
                    }
                }
            }
        }

        return (payload.ToJsonString(), mutatedFields);
    }

    private static int ChooseMutatedNumericValue(FlowEntityRowSnapshot? beforeSnapshot, string columnName)
    {
        if (beforeSnapshot is { Found: true }
            && beforeSnapshot.ColumnValues.TryGetValue(columnName, out string? existingRaw)
            && !string.IsNullOrWhiteSpace(existingRaw)
            && decimal.TryParse(existingRaw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal existingVal))
        {
            return existingVal == 777m ? 999 : 777;
        }

        return 777;
    }

    private (string? JsonBody, string InjectedField) BuildCanaryBodyJson(
        MApiSecurityEndpointNode endpoint,
        string canaryToken)
    {
        if (!RequiresRequestBody(endpoint))
        {
            return (null, string.Empty);
        }

        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        List<string> targetFieldPaths = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (IsStringType(field.TypeName)
                && !field.IsEmail
                && string.IsNullOrWhiteSpace(field.RegexPattern)
                && (!field.MaxLength.HasValue || field.MaxLength.Value >= canaryToken.Length))
            {
                string leaf = ExtractLeafName(field.FieldPath);
                if (!leaf.EndsWith("Id", StringComparison.OrdinalIgnoreCase) && seen.Add(leaf))
                {
                    targetFieldPaths.Add(field.FieldPath);
                }
            }
        }

        // Also inspect DTO CLR properties directly for apps without FluentValidation rules.
        foreach (string propName in GetWritableNonIdStringFieldNames(endpoint))
        {
            if (seen.Add(propName))
            {
                targetFieldPaths.Add(propName);
            }
        }

        if (targetFieldPaths.Count > 0)
        {
            foreach (string fieldPath in targetFieldPaths)
            {
                SetCamelCaseProperty(payload, fieldPath, JsonValue.Create(canaryToken));
            }

            return (payload.ToJsonString(), targetFieldPaths[0]);
        }

        foreach (string fallbackField in FallbackCanaryFields)
        {
            payload[fallbackField] = canaryToken;
        }

        return (payload.ToJsonString(), FallbackCanaryFields[0]);
    }

    private (string JsonBody, Dictionary<string, (string FieldName, string Tag, bool IsRichText)> InjectedTags)
        BuildStoredMarkupVerificationBodyJson(
            MApiSecurityEndpointNode endpoint,
            IReadOnlyList<string> writableStringFields,
            SimulationExecutionState? state = null,
            bool useUntaggedBaseline = false)
    {
        JsonObject? payload = null;
        if (useUntaggedBaseline && state is not null)
        {
            string? baselineJson = BuildProducerBodyForTagMode(
                endpoint,
                GetBranchSeeds(state),
                state,
                ProducerTagMode.Untagged,
                uniqueSuffix: null,
                persona: SecurityPersonaDescriptor.AuthorizedOwner);
            if (!string.IsNullOrWhiteSpace(baselineJson))
            {
                try
                {
                    payload = JsonNode.Parse(baselineJson) as JsonObject;
                }
                catch (JsonException ex)
                {
                    state.Logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Failed parsing untagged baseline JSON for C9 fallback on '{EndpointId}': {Message}",
                        endpoint.EndpointId,
                        ex.Message);
                }
            }
        }

        payload ??= _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        Dictionary<string, (string FieldName, string Tag, bool IsRichText)> injected = new(StringComparer.OrdinalIgnoreCase);

        int idx = 0;
        foreach (string fieldName in writableStringFields)
        {
            idx++;
            string safeTag = $"{OutputEncodingCanaryPrefix}{idx}_{SanitizeTag(fieldName)}";
            bool isRichText = RichTextFieldKeywords.Any(k => fieldName.Contains(k, StringComparison.OrdinalIgnoreCase));
            string marker = BuildBenignHtmlEncodingProbeMarker(safeTag, isRichText);
            SetCamelCaseProperty(payload, fieldName, JsonValue.Create(marker));
            injected[safeTag] = (fieldName, safeTag, isRichText);
        }

        return (payload.ToJsonString(), injected);
    }

    private static string BuildBenignHtmlEncodingProbeMarker(string tag, bool includeRichTextBlock)
    {
        string imgAttr = string.Concat("<img src=x on", "error=\"", tag, "\">");
        if (!includeRichTextBlock)
        {
            return imgAttr;
        }

        string scriptBlock = string.Concat("<scr", "ipt>/*", tag, "*/</scr", "ipt>");
        return string.Concat(scriptBlock, imgAttr, "<b>safe</b>");
    }

    private static (string? FieldName, string? MatchedPattern) FindUnescapedDangerousMarkup(
        string? responseBody,
        Dictionary<string, (string FieldName, string Tag, bool IsRichText)> injectedTags)
    {
        if (string.IsNullOrWhiteSpace(responseBody) || injectedTags.Count == 0)
        {
            return (null, null);
        }

        string eventMarkerPrefix = string.Concat("on", "error=\"");
        string scriptMarkerPrefix = string.Concat("<scr", "ipt>/*");

        foreach ((string tag, (string fieldName, string _, bool _)) in injectedTags)
        {
            string unescapedEvent = string.Concat(eventMarkerPrefix, tag, "\"");
            if (responseBody.Contains(unescapedEvent, StringComparison.OrdinalIgnoreCase))
            {
                return (fieldName, unescapedEvent);
            }

            string unescapedScript = string.Concat(scriptMarkerPrefix, tag, "*/");
            if (responseBody.Contains(unescapedScript, StringComparison.OrdinalIgnoreCase))
            {
                return (fieldName, unescapedScript);
            }
        }

        return (null, null);
    }

    private sealed record OwnershipFieldCandidate(
        string DtoPropertyName,
        string DbColumnName,
        bool IsTenant,
        string InferenceSource,
        string? OriginalValue = null);

    private sealed record PrivilegeFieldCandidate(
        string DtoPropertyName,
        string DbColumnName,
        string TargetValue,
        string InferenceSource,
        string? OriginalValue = null);

    private sealed record KnownPrivilegeCatalog(
        HashSet<string> AllPrivilegeValues,
        List<string> OwnerPrivilegeValues,
        HashSet<string> RoleFkColumns);

    private static string NormalizeFieldIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        return name.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
    }

    private static bool IsAuditOrConcurrencyColumn(string fieldName)
    {
        string norm = NormalizeFieldIdentifier(fieldName);
        return string.Equals(norm, "RowVersion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "ConcurrencyStamp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "Timestamp", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("LastModified", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("Updated", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("CreatedAt", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("CreatedUtc", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("CreatedDate", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrimaryKeyFieldName(string fieldName, string singularResourceName)
    {
        string norm = NormalizeFieldIdentifier(fieldName);
        string normSingularId = NormalizeFieldIdentifier($"{singularResourceName}Id");
        return string.Equals(norm, "Id", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(normSingularId)
                && string.Equals(norm, normSingularId, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> ExtractFlatScalarJsonProperties(string? responseBody)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return result;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue || unwrapped.Value.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in unwrapped.Value.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? val = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        result[prop.Name] = val.Trim();
                    }
                }
                else if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    result[prop.Name] = prop.Value.GetRawText().Trim();
                }
            }
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Could not parse response JSON for scalar field discovery: {Message}",
                ex.Message);
        }

        return result;
    }

    private static Dictionary<string, string> BuildEfPropertyToColumnMap(
        IServiceProvider rootServices,
        string? targetTableName,
        ILogger logger)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(targetTableName))
        {
            return map;
        }

        string normalizedTargetTable = NormalizeSqlTableToken(targetTableName);
        if (string.IsNullOrWhiteSpace(normalizedTargetTable))
        {
            return map;
        }

        List<IServiceProvider> providers = [rootServices];
        SecurityMeshHost? meshHost = rootServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, rootServices))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        IReadOnlyList<Type> dbContextTypes = DiscoverLoadedDbContextTypes(logger);
        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in dbContextTypes)
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' for EF property-to-column mapping: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is null || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? entityTableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(entityTableName))
                    {
                        continue;
                    }

                    if (!string.Equals(
                            NormalizeSqlTableToken(entityTableName),
                            normalizedTargetTable,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    StoreObjectIdentifier storeObject = StoreObjectIdentifier.Table(entityTableName, entityType.GetSchema());
                    foreach (IProperty prop in entityType.GetProperties())
                    {
                        string? colName = prop.GetColumnName(storeObject) ?? prop.GetColumnName();
                        if (string.IsNullOrWhiteSpace(colName))
                        {
                            continue;
                        }

                        map.TryAdd(prop.Name, colName);
                        map.TryAdd(NormalizeFieldIdentifier(prop.Name), colName);
                    }
                }
            }
        }

        return map;
    }

    private static string? ResolveEfColumnNameForProperty(
        IReadOnlyDictionary<string, string>? efPropToColMap,
        string? propertyName)
    {
        if (efPropToColMap is null || efPropToColMap.Count == 0 || string.IsNullOrWhiteSpace(propertyName))
        {
            return null;
        }

        if (efPropToColMap.TryGetValue(propertyName.Trim(), out string? exact) && !string.IsNullOrWhiteSpace(exact))
        {
            return exact;
        }

        string norm = NormalizeFieldIdentifier(propertyName);
        if (!string.IsNullOrWhiteSpace(norm)
            && efPropToColMap.TryGetValue(norm, out string? byNorm)
            && !string.IsNullOrWhiteSpace(byNorm))
        {
            return byNorm;
        }

        return null;
    }

    private static string NormalizeSqlTableToken(string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return string.Empty;
        }

        string cleaned = rawTable.Trim().Trim('"', '`', '[', ']');
        int dotIdx = cleaned.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < cleaned.Length)
        {
            cleaned = cleaned[(dotIdx + 1)..].Trim().Trim('"', '`', '[', ']');
        }

        return cleaned;
    }

    private static SecurityPersonaDescriptor? ResolveC8bRecipientPersona(
        SecurityPersonaDescriptor actorPersona,
        SimulationExecutionState state)
    {
        if (actorPersona != SecurityPersonaDescriptor.AuthorizedOwner)
        {
            return SecurityPersonaDescriptor.AuthorizedOwner;
        }

        if (SupportsCrossTenantAttacker(state))
        {
            return SecurityPersonaDescriptor.CrossTenantAttacker;
        }

        if (state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner) == true)
        {
            return SecurityPersonaDescriptor.IntraTenantNonOwner;
        }

        return null;
    }

    private static bool IsSuccessfulNonErrorDataResponse(StepExecutionResult step)
    {
        if (!step.IsSuccess)
        {
            return false;
        }

        if (FlowDataStateOracle.ContainsEntityNotFoundMarker(step.ResponseBody)
            || FlowDataStateOracle.HasZeroEffectResponseCounter(step.ResponseBody)
            || FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(step.ResponseBody))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(step.ResponseBody))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(step.ResponseBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return false;
            }

            return unwrapped.Value.ValueKind switch
            {
                JsonValueKind.Object => unwrapped.Value.EnumerateObject().Any(),
                JsonValueKind.Array => unwrapped.Value.GetArrayLength() > 0,
                JsonValueKind.Null or JsonValueKind.Undefined => false,
                _ => true
            };
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Could not parse JSON while checking data response payload: {Message}",
                ex.Message);
            return !string.IsNullOrWhiteSpace(step.ResponseBody);
        }
    }

    private static bool MatchesDeclaredFieldSet(
        IReadOnlySet<string> declaredSet,
        params string?[] candidateNames)
    {
        foreach (string? rawName in candidateNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            if (declaredSet.Contains(rawName.Trim()))
            {
                return true;
            }

            string normCandidate = NormalizeFieldIdentifier(rawName);
            foreach (string declared in declaredSet)
            {
                if (string.Equals(NormalizeFieldIdentifier(declared), normCandidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsAnyOwnershipCandidateObservableInSnapshots(
        IReadOnlyList<OwnershipFieldCandidate> candidates,
        IReadOnlyDictionary<string, string> efPropToColMap,
        FlowEntityRowSnapshot beforeSnapshot,
        FlowEntityRowSnapshot afterSnapshot,
        IReadOnlySet<string> knownOwnerIds,
        IReadOnlySet<string> knownTenantIds,
        string singularResourceName)
    {
        if (!beforeSnapshot.Found || beforeSnapshot.ColumnValues.Count == 0)
        {
            return false;
        }

        HashSet<string> snapshotNormalizedCols = new(StringComparer.OrdinalIgnoreCase);
        foreach (string col in beforeSnapshot.ColumnValues.Keys)
        {
            snapshotNormalizedCols.Add(NormalizeFieldIdentifier(col));
        }

        bool hasOwnerCandidate = false;
        bool hasTenantCandidate = false;

        foreach (OwnershipFieldCandidate cand in candidates)
        {
            if (cand.IsTenant)
            {
                hasTenantCandidate = true;
            }
            else
            {
                hasOwnerCandidate = true;
            }

            if (snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(cand.DbColumnName))
                || snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(cand.DtoPropertyName)))
            {
                return true;
            }

            if (ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efCol
                && snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(efCol)))
            {
                return true;
            }
        }

        // Value-based observability check: at least one non-PK/non-audit column in beforeSnapshot holds the actor's
        // owner/tenant ID AND still holds the same value in afterSnapshot.
        foreach ((string col, string? rawBefore) in beforeSnapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(rawBefore)
                || IsPrimaryKeyFieldName(col, singularResourceName)
                || IsAuditOrConcurrencyColumn(col))
            {
                continue;
            }

            string beforeVal = rawBefore.Trim();
            bool matchesPreValue = (hasOwnerCandidate && knownOwnerIds.Contains(beforeVal))
                || (hasTenantCandidate && knownTenantIds.Contains(beforeVal));
            if (!matchesPreValue)
            {
                continue;
            }

            if (afterSnapshot.Found
                && afterSnapshot.ColumnValues.TryGetValue(col, out string? rawAfter)
                && string.Equals(rawAfter?.Trim(), beforeVal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAnyPrivilegeCandidateObservableInSnapshots(
        IReadOnlyList<PrivilegeFieldCandidate> candidates,
        IReadOnlyDictionary<string, string> efPropToColMap,
        FlowEntityRowSnapshot beforeSnapshot,
        FlowEntityRowSnapshot afterSnapshot,
        IReadOnlySet<string> excludedOwnerTenantNormalizedCols,
        string singularResourceName)
    {
        if (!beforeSnapshot.Found || beforeSnapshot.ColumnValues.Count == 0)
        {
            return false;
        }

        HashSet<string> snapshotNormalizedCols = new(StringComparer.OrdinalIgnoreCase);
        foreach (string col in beforeSnapshot.ColumnValues.Keys)
        {
            snapshotNormalizedCols.Add(NormalizeFieldIdentifier(col));
        }

        HashSet<string> originalValues = new(StringComparer.OrdinalIgnoreCase);
        foreach (PrivilegeFieldCandidate cand in candidates)
        {
            if (snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(cand.DbColumnName))
                || snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(cand.DtoPropertyName)))
            {
                return true;
            }

            if (ResolveEfColumnNameForProperty(efPropToColMap, cand.DtoPropertyName) is { } efCol
                && snapshotNormalizedCols.Contains(NormalizeFieldIdentifier(efCol)))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(cand.OriginalValue))
            {
                originalValues.Add(cand.OriginalValue.Trim());
            }
        }

        if (originalValues.Count == 0)
        {
            return false;
        }

        foreach ((string col, string? rawBefore) in beforeSnapshot.ColumnValues)
        {
            string normCol = NormalizeFieldIdentifier(col);
            if (string.IsNullOrWhiteSpace(rawBefore)
                || IsPrimaryKeyFieldName(col, singularResourceName)
                || IsAuditOrConcurrencyColumn(col)
                || excludedOwnerTenantNormalizedCols.Contains(normCol))
            {
                continue;
            }

            string beforeVal = rawBefore.Trim();
            if (!originalValues.Contains(beforeVal))
            {
                continue;
            }

            if (afterSnapshot.Found
                && afterSnapshot.ColumnValues.TryGetValue(col, out string? rawAfter)
                && string.Equals(rawAfter?.Trim(), beforeVal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static List<OwnershipFieldCandidate> DiscoverOwnershipFieldCandidates(
        MApiSecurityEndpointNode mutatorEndpoint,
        string singularResourceName,
        FlowEntityRowSnapshot beforeSnapshot,
        string? jsonBody,
        IReadOnlySet<string> knownOwnerIds,
        IReadOnlySet<string> knownTenantIds,
        IReadOnlyDictionary<string, string>? efPropToColMap = null)
    {
        List<string> dtoProps = GetDtoPropertyNames(mutatorEndpoint);
        Dictionary<string, string> dtoByNormalized = new(StringComparer.OrdinalIgnoreCase);
        foreach (string dtoProp in dtoProps)
        {
            if (!IsPrimaryKeyFieldName(dtoProp, singularResourceName))
            {
                dtoByNormalized.TryAdd(NormalizeFieldIdentifier(dtoProp), dtoProp);
            }
        }

        Dictionary<string, (string ColName, string? Value)> dbByNormalized = new(StringComparer.OrdinalIgnoreCase);
        if (beforeSnapshot.Found && beforeSnapshot.ColumnValues.Count > 0)
        {
            foreach ((string colName, string? colVal) in beforeSnapshot.ColumnValues)
            {
                dbByNormalized.TryAdd(NormalizeFieldIdentifier(colName), (colName, colVal));
            }
        }

        List<OwnershipFieldCandidate> candidates = [];
        HashSet<string> seenDtoNormalized = new(StringComparer.OrdinalIgnoreCase);

        // 1. Primary: Data-driven discovery from DB row snapshot via direct name match OR EF property-to-column mapping (EfModelAndSql).
        if (beforeSnapshot.Found && beforeSnapshot.ColumnValues.Count > 0)
        {
            foreach (string dtoProp in dtoProps)
            {
                if (IsPrimaryKeyFieldName(dtoProp, singularResourceName))
                {
                    continue;
                }

                string normDto = NormalizeFieldIdentifier(dtoProp);
                if (seenDtoNormalized.Contains(normDto))
                {
                    continue;
                }

                string? resolvedColName = null;
                string? rawColVal = null;
                if (dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) directDb))
                {
                    resolvedColName = directDb.ColName;
                    rawColVal = directDb.Value;
                }
                else if (ResolveEfColumnNameForProperty(efPropToColMap, dtoProp) is { } efMappedCol
                    && dbByNormalized.TryGetValue(NormalizeFieldIdentifier(efMappedCol), out (string ColName, string? Value) efDb))
                {
                    resolvedColName = efDb.ColName;
                    rawColVal = efDb.Value;
                }

                if (string.IsNullOrWhiteSpace(resolvedColName) || string.IsNullOrWhiteSpace(rawColVal))
                {
                    continue;
                }

                string trimmedVal = rawColVal.Trim();
                bool isOwner = knownOwnerIds.Contains(trimmedVal);
                bool isTenant = !isOwner && knownTenantIds.Contains(trimmedVal);
                if ((isOwner || isTenant) && seenDtoNormalized.Add(normDto))
                {
                    candidates.Add(new OwnershipFieldCandidate(
                        DtoPropertyName: dtoProp,
                        DbColumnName: resolvedColName,
                        IsTenant: isTenant,
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                        OriginalValue: trimmedVal));
                }
            }
        }

        // 2. Secondary: Data-driven discovery from unwrapped response JSON (ObservedRuntime).
        Dictionary<string, string> jsonScalars = ExtractFlatScalarJsonProperties(jsonBody);
        foreach ((string jsonKey, string scalarVal) in jsonScalars)
        {
            if (IsPrimaryKeyFieldName(jsonKey, singularResourceName))
            {
                continue;
            }

            string normKey = NormalizeFieldIdentifier(jsonKey);
            if (seenDtoNormalized.Contains(normKey) || !dtoByNormalized.TryGetValue(normKey, out string? dtoProp))
            {
                continue;
            }

            bool isOwner = knownOwnerIds.Contains(scalarVal);
            bool isTenant = !isOwner && knownTenantIds.Contains(scalarVal);
            if ((isOwner || isTenant) && seenDtoNormalized.Add(normKey))
            {
                string resolvedDbCol = ResolveEfColumnNameForProperty(efPropToColMap, dtoProp) ?? jsonKey;
                candidates.Add(new OwnershipFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: resolvedDbCol,
                    IsTenant: isTenant,
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                    OriginalValue: scalarVal));
            }
        }

        // 3. Fallback hint only: OwnershipFieldNames (tagged Keyword — never promotes to Critical without DB data/behavioral proof).
        foreach (string dtoProp in dtoProps)
        {
            string normDto = NormalizeFieldIdentifier(dtoProp);
            if (seenDtoNormalized.Contains(normDto) || !OwnershipFieldNames.Contains(dtoProp))
            {
                continue;
            }

            bool isTenant = string.Equals(dtoProp, "tenantId", StringComparison.OrdinalIgnoreCase);
            string resolvedDbCol = ResolveEfColumnNameForProperty(efPropToColMap, dtoProp) ?? dtoProp;
            if (seenDtoNormalized.Add(normDto))
            {
                candidates.Add(new OwnershipFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: resolvedDbCol,
                    IsTenant: isTenant,
                    InferenceSource: SecurityFlowInferenceSources.Keyword,
                    OriginalValue: null));
            }
        }

        return candidates;
    }

    private static async Task<KnownPrivilegeCatalog> CollectKnownPrivilegeAndRoleValuesAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        HashSet<string> allValues = new(StringComparer.OrdinalIgnoreCase);
        List<string> ownerValues = [];
        HashSet<string> ownerValuesSeen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> roleFkColumns = new(StringComparer.OrdinalIgnoreCase);

        // 1. Collect non-identity JWT claim values across all supported personas (no HTTP requests).
        ClassifiedEndpointNode? sampleEndpoint = flowGraph.Nodes
            .FirstOrDefault(static n => !n.Endpoint.EndpointAuth.HasAllowAnonymous && !n.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
            ?? flowGraph.Nodes.FirstOrDefault();

        if (sampleEndpoint is not null && state.Context.AuthAdapter is not null)
        {
            SecurityPersonaDescriptor[] personasToInspect =
            [
                SecurityPersonaDescriptor.AuthorizedOwner,
                SecurityPersonaDescriptor.IntraTenantNonOwner,
                SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                SecurityPersonaDescriptor.CrossTenantAttacker
            ];

            foreach (SecurityPersonaDescriptor persona in personasToInspect)
            {
                if (state.Context.Profile == SecurityAuditProfile.SingleTenant
                    && persona == SecurityPersonaDescriptor.CrossTenantAttacker)
                {
                    continue;
                }

                if (!state.Context.AuthAdapter.SupportsPersona(persona))
                {
                    continue;
                }

                try
                {
                    SecurityAuthEnvelope? env = await AuthenticatePersonaEnvelopeAsync(
                            state,
                            persona,
                            sampleEndpoint.Endpoint,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (env is null || !env.IsSupported || string.IsNullOrWhiteSpace(env.BearerToken))
                    {
                        continue;
                    }

                    foreach ((_, string claimVal) in ExtractAllJwtClaimValues(env.BearerToken))
                    {
                        if (string.IsNullOrWhiteSpace(claimVal) || claimVal.Length > 128)
                        {
                            continue;
                        }

                        allValues.Add(claimVal);
                        if (persona == SecurityPersonaDescriptor.AuthorizedOwner && ownerValuesSeen.Add(claimVal))
                        {
                            ownerValues.Add(claimVal);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    state.Logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not inspect persona '{Persona}' JWT claims for C8c privilege catalog: {Message}",
                        persona,
                        ex.Message);
                }
            }
        }

        // 2. Include explicit PersonaRoleIds from options.
        foreach ((SecurityPersonaDescriptor persona, IReadOnlyList<string> ids) in state.PersonaRoleIdsMap)
        {
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string trimmed = id.Trim();
                allValues.Add(trimmed);
                if (persona == SecurityPersonaDescriptor.AuthorizedOwner && ownerValuesSeen.Add(trimmed))
                {
                    ownerValues.Add(trimmed);
                }
            }
        }

        // 3. Collect known role IDs/names and role FK columns from local + peer EF Core DbContexts.
        List<IServiceProvider> providers = [state.Context.HostContext.Services];
        SecurityMeshHost? meshHost = state.Context.HostContext.Services.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, state.Context.HostContext.Services))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in DiscoverLoadedDbContextTypes(state.Logger))
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    state.Logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' while building C8c privilege catalog: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is null || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? tableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(tableName))
                    {
                        continue;
                    }

                    StoreObjectIdentifier storeObject = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());

                    // Collect any EF foreign key pointing to a Role/Permission entity.
                    foreach (IForeignKey fk in entityType.GetForeignKeys())
                    {
                        string principalTable = fk.PrincipalEntityType.GetTableName() ?? string.Empty;
                        string principalClr = fk.PrincipalEntityType.ClrType.Name;
                        if (principalTable.Contains("role", StringComparison.OrdinalIgnoreCase)
                            || principalClr.Contains("role", StringComparison.OrdinalIgnoreCase)
                            || principalTable.Contains("permission", StringComparison.OrdinalIgnoreCase)
                            || principalClr.Contains("permission", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (IProperty fkProp in fk.Properties)
                            {
                                roleFkColumns.Add(NormalizeFieldIdentifier(fkProp.Name));
                                string? colName = fkProp.GetColumnName(storeObject) ?? fkProp.GetColumnName();
                                if (!string.IsNullOrWhiteSpace(colName))
                                {
                                    roleFkColumns.Add(NormalizeFieldIdentifier(colName));
                                }
                            }
                        }
                    }

                    // Query distinct PK and Name/Code values from Role tables.
                    string clrName = entityType.ClrType.Name;
                    bool looksLikeRoleEntity =
                        (tableName.Contains("role", StringComparison.OrdinalIgnoreCase)
                            || clrName.Contains("role", StringComparison.OrdinalIgnoreCase))
                        && !tableName.Contains("user", StringComparison.OrdinalIgnoreCase)
                        && !clrName.Contains("user", StringComparison.OrdinalIgnoreCase)
                        && !tableName.Contains("feature", StringComparison.OrdinalIgnoreCase);

                    if (!looksLikeRoleEntity)
                    {
                        continue;
                    }

                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is { Properties.Count: 1 })
                    {
                        string? pkCol = pk.Properties[0].GetColumnName(storeObject) ?? pk.Properties[0].GetColumnName();
                        if (!string.IsNullOrWhiteSpace(pkCol))
                        {
                            await QueryDistinctColumnValuesAsync(
                                    dbContext,
                                    tableName,
                                    entityType.GetSchema(),
                                    pkCol,
                                    allValues,
                                    state.Logger,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }

                    foreach (IProperty prop in entityType.GetProperties())
                    {
                        if (prop.ClrType != typeof(string))
                        {
                            continue;
                        }

                        if (string.Equals(prop.Name, "Name", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "NormalizedName", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "Code", StringComparison.OrdinalIgnoreCase))
                        {
                            string? colName = prop.GetColumnName(storeObject) ?? prop.GetColumnName();
                            if (!string.IsNullOrWhiteSpace(colName))
                            {
                                await QueryDistinctColumnValuesAsync(
                                        dbContext,
                                        tableName,
                                        entityType.GetSchema(),
                                        colName,
                                        allValues,
                                        state.Logger,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
        }

        return new KnownPrivilegeCatalog(allValues, ownerValues, roleFkColumns);
    }

    private static string PickEscalatedPrivilegeValue(string? currentValue, KnownPrivilegeCatalog catalog)
    {
        string trimmedCurrent = currentValue?.Trim() ?? string.Empty;
        bool currentIsGuid = Guid.TryParse(trimmedCurrent, out _);

        foreach (string ownerVal in catalog.OwnerPrivilegeValues)
        {
            if (string.Equals(ownerVal, trimmedCurrent, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool ownerIsGuid = Guid.TryParse(ownerVal, out _);
            if (ownerIsGuid == currentIsGuid)
            {
                return ownerVal;
            }
        }

        foreach (string anyVal in catalog.AllPrivilegeValues)
        {
            if (string.Equals(anyVal, trimmedCurrent, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool anyIsGuid = Guid.TryParse(anyVal, out _);
            if (anyIsGuid == currentIsGuid)
            {
                return anyVal;
            }
        }

        if (currentIsGuid)
        {
            return Guid.NewGuid().ToString("D");
        }

        return string.Equals(trimmedCurrent, "Admin", StringComparison.OrdinalIgnoreCase)
            ? "SuperAdmin"
            : "Admin";
    }

    private static List<PrivilegeFieldCandidate> DiscoverPrivilegeFieldCandidates(
        MApiSecurityEndpointNode mutatorEndpoint,
        MApiSecurityEndpointNode? producerEndpoint,
        string singularResourceName,
        FlowEntityRowSnapshot beforeSnapshot,
        string? jsonBody,
        IReadOnlySet<string> excludedOwnerTenantNormalizedCols,
        KnownPrivilegeCatalog catalog,
        IReadOnlyDictionary<string, string>? efPropToColMap = null)
    {
        List<string> mutatorProps = GetDtoPropertyNames(mutatorEndpoint);
        HashSet<string>? producerNormalizedProps = null;
        if (producerEndpoint is not null)
        {
            List<string> prodList = GetDtoPropertyNames(producerEndpoint);
            if (prodList.Count > 0)
            {
                producerNormalizedProps = new HashSet<string>(
                    prodList.Select(NormalizeFieldIdentifier),
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        Dictionary<string, (string ColName, string? Value)> dbByNormalized = new(StringComparer.OrdinalIgnoreCase);
        if (beforeSnapshot.Found && beforeSnapshot.ColumnValues.Count > 0)
        {
            foreach ((string colName, string? colVal) in beforeSnapshot.ColumnValues)
            {
                dbByNormalized.TryAdd(NormalizeFieldIdentifier(colName), (colName, colVal));
            }
        }

        Dictionary<string, (string JsonKey, string Value)> jsonByNormalized = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string jsonKey, string scalarVal) in ExtractFlatScalarJsonProperties(jsonBody))
        {
            jsonByNormalized.TryAdd(NormalizeFieldIdentifier(jsonKey), (jsonKey, scalarVal));
        }

        List<PrivilegeFieldCandidate> candidates = [];
        HashSet<string> seenNormalized = new(StringComparer.OrdinalIgnoreCase);

        // 1. Schema + data-driven discovery on update-only (server-managed) DTO properties:
        //    - Initial DB/JSON value matches any persona JWT role/claim or DB Role value (EfModelAndSql / ObservedRuntime), OR
        //    - Column is an EF foreign key to a Role/Permission table (EfModelAndSql).
        //    Legitimate user-editable update-only fields (such as Ticket.Status = "Open") do NOT match role/claim values
        //    and are NOT flagged, preventing false positives.
        foreach (string dtoProp in mutatorProps)
        {
            string normDto = NormalizeFieldIdentifier(dtoProp);
            if (IsPrimaryKeyFieldName(dtoProp, singularResourceName)
                || excludedOwnerTenantNormalizedCols.Contains(normDto)
                || IsAuditOrConcurrencyColumn(dtoProp))
            {
                continue;
            }

            bool isUpdateOnly = producerNormalizedProps is null || !producerNormalizedProps.Contains(normDto);
            if (!isUpdateOnly)
            {
                continue;
            }

            string? efMappedCol = ResolveEfColumnNameForProperty(efPropToColMap, dtoProp);
            string? normEfMappedCol = string.IsNullOrWhiteSpace(efMappedCol)
                ? null
                : NormalizeFieldIdentifier(efMappedCol);

            bool hasDbEntry = dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbEntry);
            if (!hasDbEntry && !string.IsNullOrWhiteSpace(normEfMappedCol))
            {
                hasDbEntry = dbByNormalized.TryGetValue(normEfMappedCol, out dbEntry);
            }

            if (hasDbEntry)
            {
                bool matchesKnownPrivilegeVal = !string.IsNullOrWhiteSpace(dbEntry.Value)
                    && catalog.AllPrivilegeValues.Contains(dbEntry.Value.Trim());
                bool isRoleFk = catalog.RoleFkColumns.Contains(normDto)
                    || (!string.IsNullOrWhiteSpace(normEfMappedCol) && catalog.RoleFkColumns.Contains(normEfMappedCol))
                    || catalog.RoleFkColumns.Contains(NormalizeFieldIdentifier(dbEntry.ColName));

                if ((matchesKnownPrivilegeVal || isRoleFk) && seenNormalized.Add(normDto))
                {
                    candidates.Add(new PrivilegeFieldCandidate(
                        DtoPropertyName: dtoProp,
                        DbColumnName: dbEntry.ColName,
                        TargetValue: PickEscalatedPrivilegeValue(dbEntry.Value, catalog),
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                        OriginalValue: dbEntry.Value?.Trim()));
                    continue;
                }
            }

            if (jsonByNormalized.TryGetValue(normDto, out (string JsonKey, string Value) jsonEntry)
                && catalog.AllPrivilegeValues.Contains(jsonEntry.Value.Trim())
                && seenNormalized.Add(normDto))
            {
                string resolvedDbCol = hasDbEntry
                    ? dbEntry.ColName
                    : (efMappedCol ?? jsonEntry.JsonKey);
                candidates.Add(new PrivilegeFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: resolvedDbCol,
                    TargetValue: PickEscalatedPrivilegeValue(jsonEntry.Value, catalog),
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                    OriginalValue: jsonEntry.Value.Trim()));
            }
        }

        // 2. Fallback hint only: PrivilegeFieldNames (tagged Keyword — capped at Medium / Suspected without data/schema proof).
        foreach (string dtoProp in mutatorProps)
        {
            string normDto = NormalizeFieldIdentifier(dtoProp);
            if (seenNormalized.Contains(normDto)
                || IsPrimaryKeyFieldName(dtoProp, singularResourceName)
                || excludedOwnerTenantNormalizedCols.Contains(normDto)
                || !PrivilegeFieldNames.Contains(dtoProp))
            {
                continue;
            }

            string? efMappedCol = ResolveEfColumnNameForProperty(efPropToColMap, dtoProp);
            string? normEfMappedCol = string.IsNullOrWhiteSpace(efMappedCol)
                ? null
                : NormalizeFieldIdentifier(efMappedCol);
            bool hasDbMatch = dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbMatch)
                || (!string.IsNullOrWhiteSpace(normEfMappedCol) && dbByNormalized.TryGetValue(normEfMappedCol, out dbMatch));

            string? currentVal = hasDbMatch
                ? dbMatch.Value
                : (jsonByNormalized.TryGetValue(normDto, out (string JsonKey, string Value) jsonMatch) ? jsonMatch.Value : null);
            string dbCol = hasDbMatch
                ? dbMatch.ColName
                : (efMappedCol ?? dtoProp);

            if (seenNormalized.Add(normDto))
            {
                candidates.Add(new PrivilegeFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: dbCol,
                    TargetValue: PickEscalatedPrivilegeValue(currentVal, catalog),
                    InferenceSource: SecurityFlowInferenceSources.Keyword,
                    OriginalValue: currentVal?.Trim()));
            }
        }

        return candidates;
    }

    private string BuildOwnershipHijackBodyJson(
        MApiSecurityEndpointNode endpoint,
        string? readResponseBody,
        string entityId,
        string targetOwnerUserId,
        string targetTenantId,
        IReadOnlyList<OwnershipFieldCandidate>? discoveredCandidates = null)
    {
        JsonObject payload = TryExtractUnwrappedObjectCopy(readResponseBody)
            ?? _boundaryExtractor.BuildBaselinePayload(endpoint)
            ?? new JsonObject();

        Dictionary<string, OwnershipFieldCandidate> byNormalized = new(StringComparer.OrdinalIgnoreCase);
        if (discoveredCandidates is not null)
        {
            foreach (OwnershipFieldCandidate cand in discoveredCandidates)
            {
                byNormalized.TryAdd(NormalizeFieldIdentifier(cand.DtoPropertyName), cand);
            }
        }

        foreach (string propName in GetDtoPropertyNames(endpoint))
        {
            string camel = ToCamelCase(propName);
            string norm = NormalizeFieldIdentifier(propName);
            if (string.Equals(propName, "id", StringComparison.OrdinalIgnoreCase))
            {
                payload[camel] = entityId;
            }
            else if (byNormalized.TryGetValue(norm, out OwnershipFieldCandidate? cand))
            {
                payload[camel] = cand.IsTenant ? targetTenantId : targetOwnerUserId;
            }
            else if (discoveredCandidates is null)
            {
                if (string.Equals(propName, "ownerId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(propName, "createdBy", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(propName, "creatorUserId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(propName, "userId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(propName, "ownerUserId", StringComparison.OrdinalIgnoreCase))
                {
                    payload[camel] = targetOwnerUserId;
                }
                else if (string.Equals(propName, "tenantId", StringComparison.OrdinalIgnoreCase))
                {
                    payload[camel] = targetTenantId;
                }
            }
        }

        return payload.ToJsonString();
    }

    private string BuildPrivilegeFieldInjectionBodyJson(
        MApiSecurityEndpointNode endpoint,
        string? readResponseBody,
        string entityId,
        IReadOnlyList<PrivilegeFieldCandidate>? discoveredCandidates = null)
    {
        JsonObject payload = TryExtractUnwrappedObjectCopy(readResponseBody)
            ?? _boundaryExtractor.BuildBaselinePayload(endpoint)
            ?? new JsonObject();

        Dictionary<string, PrivilegeFieldCandidate> byNormalized = new(StringComparer.OrdinalIgnoreCase);
        if (discoveredCandidates is not null)
        {
            foreach (PrivilegeFieldCandidate cand in discoveredCandidates)
            {
                byNormalized.TryAdd(NormalizeFieldIdentifier(cand.DtoPropertyName), cand);
            }
        }

        Type? bodyType = !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName)
            ? IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName)
            : null;
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                string camel = ToCamelCase(prop.Name);
                string norm = NormalizeFieldIdentifier(prop.Name);
                Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

                if (string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase))
                {
                    payload[camel] = ConvertValueForClrType(entityId, unwrapped);
                }
                else if (byNormalized.TryGetValue(norm, out PrivilegeFieldCandidate? cand))
                {
                    if (unwrapped == typeof(bool))
                    {
                        payload[camel] = true;
                    }
                    else if (IsNumericClrType(unwrapped))
                    {
                        payload[camel] = int.TryParse(cand.TargetValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                            ? num
                            : 1;
                    }
                    else
                    {
                        payload[camel] = ConvertValueForClrType(cand.TargetValue, unwrapped);
                    }
                }
                else if (discoveredCandidates is null && PrivilegeFieldNames.Contains(prop.Name))
                {
                    if (unwrapped == typeof(bool))
                    {
                        payload[camel] = true;
                    }
                    else if (IsNumericClrType(unwrapped))
                    {
                        payload[camel] = 1;
                    }
                    else
                    {
                        payload[camel] = "Admin";
                    }
                }
            }
        }
        else
        {
            foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
            {
                string leaf = ExtractLeafName(field.FieldPath);
                string norm = NormalizeFieldIdentifier(leaf);
                string typeName = field.TypeName ?? string.Empty;
                bool isBool = typeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(typeName, "bool", StringComparison.OrdinalIgnoreCase);
                bool isNumeric = typeName.Contains("Int32", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase);

                if (string.Equals(leaf, "Id", StringComparison.OrdinalIgnoreCase))
                {
                    SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create(entityId));
                }
                else if (byNormalized.TryGetValue(norm, out PrivilegeFieldCandidate? cand))
                {
                    JsonNode? val = isBool
                        ? JsonValue.Create(true)
                        : isNumeric
                            ? JsonValue.Create(int.TryParse(cand.TargetValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) ? num : 1)
                            : JsonValue.Create(cand.TargetValue);
                    SetCamelCaseProperty(payload, field.FieldPath, val);
                }
                else if (discoveredCandidates is null && PrivilegeFieldNames.Contains(leaf))
                {
                    JsonNode? val = isBool
                        ? JsonValue.Create(true)
                        : isNumeric
                            ? JsonValue.Create(1)
                            : JsonValue.Create("Admin");
                    SetCamelCaseProperty(payload, field.FieldPath, val);
                }
            }
        }

        return payload.ToJsonString();
    }

    private string BuildPrivilegeGrantBodyJson(
        MApiSecurityEndpointNode endpoint,
        string? targetRoleId,
        IReadOnlyList<string> candidateFeatures)
    {
        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    string camel = ToCamelCase(prop.Name);
                    Type propType = prop.PropertyType;

                    if (prop.Name.Contains("role", StringComparison.OrdinalIgnoreCase)
                        && prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(targetRoleId))
                    {
                        payload[camel] = targetRoleId;
                    }
                    else if (typeof(IEnumerable<string>).IsAssignableFrom(propType) && propType != typeof(string))
                    {
                        JsonArray arr = [];
                        foreach (string code in candidateFeatures)
                        {
                            arr.Add(code);
                        }

                        payload[camel] = arr;
                    }
                    else if (propType == typeof(string)
                        && (prop.Name.Contains("feature", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("permission", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("scope", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("code", StringComparison.OrdinalIgnoreCase))
                        && candidateFeatures.Count > 0)
                    {
                        payload[camel] = candidateFeatures[0];
                    }
                }
            }
        }

        return payload.ToJsonString();
    }

    private string? BuildRevokeTokenBodyJson(
        MApiSecurityEndpointNode endpoint,
        string? jti,
        bool allowGenericJtiFallback = true)
    {
        if (!RequiresRequestBody(endpoint))
        {
            return null;
        }

        List<string> dtoProps = GetDtoPropertyNames(endpoint);
        bool hasExplicitJtiProp = dtoProps.Any(static p =>
            string.Equals(p, "jti", StringComparison.OrdinalIgnoreCase)
            || p.Contains("tokenId", StringComparison.OrdinalIgnoreCase));

        // For non-keyword Priority 3 observation candidates without an explicit jti/tokenId property,
        // send an empty JSON object when the body parameter is optional so only genuine revocation
        // endpoints (extracting jti from the Bearer token) produce a jti SQL write.
        if (!allowGenericJtiFallback && !hasExplicitJtiProp)
        {
            MApiParameterDescriptor? bodyParam = endpoint.Transport.Parameters.FirstOrDefault(
                static p => string.Equals(p.Source, "Body", StringComparison.OrdinalIgnoreCase));
            if (bodyParam is null || bodyParam.IsOptional || dtoProps.Count == 0)
            {
                return "{}";
            }

            JsonObject nonJtiPayload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
            return nonJtiPayload.ToJsonString();
        }

        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        if (!string.IsNullOrWhiteSpace(jti))
        {
            bool setExplicitly = false;
            foreach (string propName in dtoProps)
            {
                if (string.Equals(propName, "jti", StringComparison.OrdinalIgnoreCase)
                    || propName.Contains("tokenId", StringComparison.OrdinalIgnoreCase))
                {
                    payload[ToCamelCase(propName)] = jti;
                    setExplicitly = true;
                }
            }

            if (!setExplicitly && payload.Count == 0)
            {
                payload["jti"] = jti;
            }
        }

        return payload.ToJsonString();
    }

    private string BuildIdBodyJson(MApiSecurityEndpointNode endpoint, string entityId)
    {
        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        payload["id"] = ConvertIdForField(endpoint, "id", entityId);
        return payload.ToJsonString();
    }

    private (string RequestUrl, string? JsonBody) BuildCrossResourcePivotRequest(
        InferredResourceLink link,
        string foreignId,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds,
        SimulationExecutionState state)
    {
        if (string.Equals(link.TargetBindingSource, "Route", StringComparison.OrdinalIgnoreCase))
        {
            string routeUrl = MaterializeRoute(
                link.Consumer.Endpoint,
                resourceId: foreignId,
                namedOverride: (link.ConsumerParameterOrProperty, foreignId));
            string? body = RequiresRequestBody(link.Consumer.Endpoint)
                ? BuildProducerBodyJson(link.Consumer.Endpoint, branchSeeds, state)
                : null;
            return (routeUrl, body);
        }

        string baseUrl = MaterializeRoute(link.Consumer.Endpoint, resourceId: null);
        if (string.Equals(link.TargetBindingSource, "Query", StringComparison.OrdinalIgnoreCase))
        {
            string separator = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string urlWithQuery = $"{baseUrl}{separator}{Uri.EscapeDataString(link.ConsumerParameterOrProperty)}={Uri.EscapeDataString(foreignId)}";
            string? body = RequiresRequestBody(link.Consumer.Endpoint)
                ? BuildProducerBodyJson(link.Consumer.Endpoint, branchSeeds, state)
                : null;
            return (urlWithQuery, body);
        }

        string baseBodyJson = BuildProducerBodyJson(link.Consumer.Endpoint, branchSeeds, state) ?? "{}";
        JsonObject payload = JsonNode.Parse(baseBodyJson)?.AsObject() ?? new JsonObject();
        JsonNode typedValue = ConvertIdForField(link.Consumer.Endpoint, link.ConsumerParameterOrProperty, foreignId);
        SetCamelCaseProperty(payload, link.ConsumerParameterOrProperty, typedValue);

        return (baseUrl, payload.ToJsonString());
    }

    private static List<string> NormalizeRouteSegments(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return [];
        }

        string pathOnly = routeTemplate.Split('?', '#')[0];
        string[] rawSegments = pathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> normalized = [];
        foreach (string seg in rawSegments)
        {
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                string inner = seg[1..^1];
                int colon = inner.IndexOf(':');
                string paramName = colon >= 0 ? inner[..colon] : inner;
                if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase))
                {
                    normalized.Add("v1");
                }
                else
                {
                    normalized.Add("{param}");
                }
            }
            else if (seg.Length >= 2
                && (seg[0] == 'v' || seg[0] == 'V')
                && seg[1..].All(char.IsDigit))
            {
                normalized.Add("v1");
            }
            else
            {
                normalized.Add(seg.ToLowerInvariant());
            }
        }

        return normalized;
    }

    private static bool IsExactRevokeRouteMatch(IReadOnlyList<string> grantSegments, IReadOnlyList<string> deleteSegments)
    {
        if (grantSegments.Count == 0 || deleteSegments.Count < grantSegments.Count)
        {
            return false;
        }

        if (deleteSegments.Count != grantSegments.Count && deleteSegments.Count != grantSegments.Count + 1)
        {
            return false;
        }

        for (int i = 0; i < grantSegments.Count; i++)
        {
            if (!string.Equals(grantSegments[i], deleteSegments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (deleteSegments.Count == grantSegments.Count + 1
            && !string.Equals(deleteSegments[^1], "{param}", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static ClassifiedEndpointNode? FindMatchingRevokeEndpoint(
        ResourceFlowGraph flowGraph,
        ClassifiedEndpointNode grantEndpoint,
        IReadOnlySet<string>? grantWriteTables)
    {
        List<string> grantSegments = NormalizeRouteSegments(grantEndpoint.Endpoint.Transport.RouteTemplate);

        List<ClassifiedEndpointNode> deleteCandidates = flowGraph.Nodes
            .Where(n => !string.Equals(n.Endpoint.EndpointId, grantEndpoint.Endpoint.EndpointId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(n.Endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (deleteCandidates.Count == 0)
        {
            return null;
        }

        // Tier 1: Exact normalized route path match (same path or same path + trailing item {param}).
        // Never picks a shorter parent-entity delete or an unrelated sibling DELETE in the same controller/family.
        ClassifiedEndpointNode? exactRouteMatch = deleteCandidates
            .Where(n => IsExactRevokeRouteMatch(grantSegments, NormalizeRouteSegments(n.Endpoint.Transport.RouteTemplate)))
            .OrderByDescending(n => string.Equals(
                n.Endpoint.Transport.ControllerTypeName,
                grantEndpoint.Endpoint.Transport.ControllerTypeName,
                StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (exactRouteMatch is not null)
        {
            return exactRouteMatch;
        }

        // Tier 2: Exact target table match against the table(s) grantEndpoint actually wrote to.
        if (grantWriteTables is { Count: > 0 })
        {
            List<ClassifiedEndpointNode> tableMatches = [];
            foreach (ClassifiedEndpointNode cand in deleteCandidates)
            {
                List<string> candSegments = NormalizeRouteSegments(cand.Endpoint.Transport.RouteTemplate);
                if (candSegments.Count < grantSegments.Count)
                {
                    continue;
                }

                bool touchesGrantTable = false;
                foreach (string touched in cand.Endpoint.ValidationAndStorage.TouchedTables)
                {
                    string norm = NormalizeSqlTableToken(touched);
                    if (!string.IsNullOrWhiteSpace(norm) && grantWriteTables.Contains(norm))
                    {
                        touchesGrantTable = true;
                        break;
                    }
                }

                if (!touchesGrantTable && !string.IsNullOrWhiteSpace(cand.Endpoint.ValidationAndStorage.MappedEntityTypeName))
                {
                    string clrShort = cand.Endpoint.ValidationAndStorage.MappedEntityTypeName.Split('.')[^1];
                    string normClr = NormalizeSqlTableToken(clrShort);
                    string pluralClr = normClr + "s";
                    if (grantWriteTables.Contains(normClr) || grantWriteTables.Contains(pluralClr))
                    {
                        touchesGrantTable = true;
                    }
                }

                if (touchesGrantTable)
                {
                    tableMatches.Add(cand);
                }
            }

            if (tableMatches.Count > 0)
            {
                return tableMatches
                    .OrderByDescending(n => string.Equals(
                        n.Endpoint.Transport.ControllerTypeName,
                        grantEndpoint.Endpoint.Transport.ControllerTypeName,
                        StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
                    .First();
            }
        }

        return null;
    }

    private static (HashSet<string> WriteTables, HashSet<string> ReferencedIds) CollectObservedWriteTablesAndIds(
        StepExecutionResult step,
        FlowDataDelta? delta)
    {
        HashSet<string> writeTables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> referencedIds = new(StringComparer.OrdinalIgnoreCase);

        void AddTable(string? rawTable)
        {
            if (string.IsNullOrWhiteSpace(rawTable)
                || ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(rawTable)
                || SecurityMeshHost.IsPassiveInfrastructureTable(rawTable))
            {
                return;
            }

            string norm = NormalizeSqlTableToken(rawTable);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                writeTables.Add(norm);
            }
        }

        void AddIds(IEnumerable<string>? ids)
        {
            if (ids is null)
            {
                return;
            }

            foreach (string id in ids)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    referencedIds.Add(id.Trim());
                }
            }
        }

        foreach (PeerSqlWriteEventRecord ev in step.LocalSqlWriteEvents)
        {
            if (string.IsNullOrWhiteSpace(ev.TableName)
                || ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(ev.TableName)
                || SecurityMeshHost.IsPassiveInfrastructureTable(ev.TableName))
            {
                continue;
            }

            AddTable(ev.TableName);
            AddIds(ev.ReferencedIds);
        }

        foreach (string table in step.LocalSqlWriteTables)
        {
            AddTable(table);
        }

        if (writeTables.Count > 0)
        {
            AddIds(step.LocalSqlInsertParameterValues);
            AddIds(step.LocalSqlWhereParameterValues);
        }

        foreach (MeshHttpCallRecord call in step.PeerCalls)
        {
            if (call.PeerSqlWriteEvents is { Count: > 0 })
            {
                foreach (PeerSqlWriteEventRecord ev in call.PeerSqlWriteEvents)
                {
                    if (string.IsNullOrWhiteSpace(ev.TableName)
                        || ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(ev.TableName)
                        || SecurityMeshHost.IsPassiveInfrastructureTable(ev.TableName))
                    {
                        continue;
                    }

                    AddTable(ev.TableName);
                    AddIds(ev.ReferencedIds);
                }
            }

            if (call.PeerSqlWriteTables is { Count: > 0 })
            {
                foreach (string table in call.PeerSqlWriteTables)
                {
                    AddTable(table);
                }
            }

            if (call.PeerSqlWriteCount > 0)
            {
                AddIds(call.PeerSqlInsertReferencedIds);
                AddIds(call.PeerSqlMutationReferencedIds);
                AddIds(call.PeerSqlReferencedIds);
            }
        }

        if (delta is not null)
        {
            foreach (string table in delta.PeerSqlWriteTables)
            {
                AddTable(table);
            }

            AddIds(delta.PeerSqlMutationIds);
        }

        return (writeTables, referencedIds);
    }

    private static bool ReferencesIdentifier(HashSet<string> referencedIds, string? identifier)
    {
        if (referencedIds.Count == 0 || string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        string trimmed = identifier.Trim();
        if (referencedIds.Contains(trimmed))
        {
            return true;
        }

        if (Guid.TryParse(trimmed, out Guid parsed) && parsed != Guid.Empty)
        {
            if (referencedIds.Contains(parsed.ToString("D")) || referencedIds.Contains(parsed.ToString("N")))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> RestoreGrantedPrivilegesAsync(
        ResourceFlowGraph flowGraph,
        ClassifiedEndpointNode grantEndpoint,
        string targetRoleId,
        IReadOnlyList<string> grantedFeatures,
        SimulationExecutionState state,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? grantWriteTables = null,
        (ClassifiedEndpointNode Node, string Url, string? Body)? verifyTarget = null,
        SecurityPersonaDescriptor? verifyPersona = null)
    {
        ClassifiedEndpointNode? revokeGrantEndpoint = FindMatchingRevokeEndpoint(
            flowGraph,
            grantEndpoint,
            grantWriteTables);

        if (revokeGrantEndpoint is null)
        {
            state.Logger.LogWarning(
                "[CombinatorialFlowMatrixRunner] No matching revoke DELETE endpoint found for grant '{GrantEndpoint}' (RoleId='{RoleId}'); skipping restore without invoking unrelated DELETE endpoints.",
                grantEndpoint.Endpoint.EndpointId,
                targetRoleId);
            return false;
        }

        List<string> featuresToRemove = grantedFeatures.Count > 0 ? [.. grantedFeatures] : [];
        if (featuresToRemove.Count == 0)
        {
            return false;
        }

        bool allRevokesSucceeded = true;
        foreach (string feature in featuresToRemove)
        {
            try
            {
                string restoreUrl = MaterializeRestoreRoute(revokeGrantEndpoint.Endpoint, targetRoleId, feature);
                StepExecutionResult revokeResult = await SendStepAsync(
                        state,
                        revokeGrantEndpoint.Endpoint,
                        restoreUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        jsonBody: null,
                        stepIndex: 3,
                        chainLabel: "RestorePrivilegeGrant",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!revokeResult.IsSuccess)
                {
                    allRevokesSucceeded = false;
                    state.Logger.LogWarning(
                        "[CombinatorialFlowMatrixRunner] Privilege restore via '{RevokeEndpoint}' failed for feature '{Feature}' on role '{RoleId}' with HTTP {StatusCode}.",
                        revokeGrantEndpoint.Endpoint.EndpointId,
                        feature,
                        targetRoleId,
                        revokeResult.StatusCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                allRevokesSucceeded = false;
                state.Logger.LogWarning(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Failed restoring granted privilege '{Feature}' for role '{RoleId}': {Message}",
                    feature,
                    targetRoleId,
                    ex.Message);
            }
        }

        if (!allRevokesSucceeded)
        {
            return false;
        }

        if (verifyTarget.HasValue && verifyPersona.HasValue && state.HasBudget(1))
        {
            StepExecutionResult postRestoreCheck = await SendStepAsync(
                    state,
                    verifyTarget.Value.Node.Endpoint,
                    verifyTarget.Value.Url,
                    verifyPersona.Value,
                    verifyTarget.Value.Body,
                    stepIndex: 4,
                    chainLabel: "PostRestoreVerifyDenied",
                    cancellationToken)
                .ConfigureAwait(false);

            if (postRestoreCheck.IsSuccess
                || postRestoreCheck.IsTransientRejection
                || FlowDataStateOracle.IsTransientRejectionStatus(postRestoreCheck.StatusCode))
            {
                state.Logger.LogWarning(
                    "[CombinatorialFlowMatrixRunner] Privilege restore verification failed: '{TargetEndpoint}' returned HTTP {StatusCode} for {Persona} after calling '{RevokeEndpoint}'.",
                    verifyTarget.Value.Node.Endpoint.EndpointId,
                    postRestoreCheck.StatusCode,
                    verifyPersona.Value,
                    revokeGrantEndpoint.Endpoint.EndpointId);
                return false;
            }
        }

        return true;
    }

    private static string MaterializeRestoreRoute(MApiSecurityEndpointNode endpoint, string roleId, string featureCode)
    {
        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate) ? "/" : endpoint.Transport.RouteTemplate;
        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            if (paramName.Contains("role", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "id", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.EscapeDataString(roleId);
            }

            return Uri.EscapeDataString(featureCode);
        });
    }

    private async Task<(string OwnerUserId, string OwnerTenantId)> ResolveOwnerIdentityAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        string userId = state.Context.UserAId;
        string tenantId = state.Context.TenantAId;

        if (state.Context.AuthAdapter is null)
        {
            return (userId, tenantId);
        }

        MApiSecurityEndpointNode? sampleEndpoint = flowGraph.Nodes.FirstOrDefault()?.Endpoint;
        try
        {
            using HttpRequestMessage? probeReq = await state.Context
                .CreateAuthenticatedRequestAsync(
                    HttpMethod.Get,
                    sampleEndpoint?.Transport.RouteTemplate ?? "/",
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    sampleEndpoint,
                    jsonBody: null,
                    cancellationToken)
                .ConfigureAwait(false);

            string? authHeader = probeReq?.Headers.Authorization?.ToString();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                string? jwtSub = ExtractJwtClaimValue(authHeader, "sub")
                    ?? ExtractJwtClaimValue(authHeader, "nameid")
                    ?? ExtractJwtClaimValue(authHeader, "user_id");
                string? jwtTenant = ExtractJwtClaimValue(authHeader, "tenant_id")
                    ?? ExtractJwtClaimValue(authHeader, "tenantId")
                    ?? ExtractJwtClaimValue(authHeader, "tid");

                if (!string.IsNullOrWhiteSpace(jwtSub))
                {
                    userId = jwtSub;
                }

                if (!string.IsNullOrWhiteSpace(jwtTenant))
                {
                    tenantId = jwtTenant;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.Logger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Could not inspect AuthorizedOwner JWT claims; using context defaults: {Message}",
                ex.Message);
        }

        return (userId, tenantId);
    }

    private static string? ExtractJwtClaimValue(string? authorizationHeader, string claimName)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return null;
        }

        string token = authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorizationHeader["Bearer ".Length..].Trim()
            : authorizationHeader.Trim();

        string[] parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            string payloadBase64 = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = payloadBase64.Length % 4;
            if (mod > 0)
            {
                payloadBase64 += new string('=', 4 - mod);
            }

            byte[] bytes = Convert.FromBase64String(payloadBase64);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, claimName, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        return prop.Value.GetString();
                    }

                    if (prop.Value.ValueKind == JsonValueKind.Number)
                    {
                        return prop.Value.GetRawText();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Unable to decode JWT payload while reading claim '{ClaimName}': {Message}",
                claimName,
                ex.Message);
        }

        return null;
    }

    private static readonly HashSet<string> NonRoleJwtClaimNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "iss",
        "aud",
        "exp",
        "nbf",
        "iat",
        "jti",
        "sub",
        "uid",
        "user_id",
        "userId",
        "UserGuid",
        "UserIdentifier",
        "Username",
        "unique_name",
        "preferred_username",
        "email",
        "tenant_id",
        "tenantId",
        "tid"
    };

    private static List<(string ClaimName, string Value)> ExtractAllJwtClaimValues(string? authorizationHeader)
    {
        List<(string ClaimName, string Value)> claims = [];
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return claims;
        }

        string token = authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorizationHeader["Bearer ".Length..].Trim()
            : authorizationHeader.Trim();

        string[] parts = token.Split('.');
        if (parts.Length < 2)
        {
            return claims;
        }

        try
        {
            string payloadBase64 = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = payloadBase64.Length % 4;
            if (mod > 0)
            {
                payloadBase64 += new string('=', 4 - mod);
            }

            byte[] bytes = Convert.FromBase64String(payloadBase64);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return claims;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (NonRoleJwtClaimNames.Contains(prop.Name))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? strVal = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(strVal))
                    {
                        claims.Add((prop.Name, strVal.Trim()));
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    string rawNum = prop.Value.GetRawText().Trim();
                    if (!string.IsNullOrWhiteSpace(rawNum))
                    {
                        claims.Add((prop.Name, rawNum));
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement elem in prop.Value.EnumerateArray())
                    {
                        if (elem.ValueKind == JsonValueKind.String)
                        {
                            string? strElem = elem.GetString();
                            if (!string.IsNullOrWhiteSpace(strElem))
                            {
                                claims.Add((prop.Name, strElem.Trim()));
                            }
                        }
                        else if (elem.ValueKind == JsonValueKind.Number)
                        {
                            string rawElem = elem.GetRawText().Trim();
                            if (!string.IsNullOrWhiteSpace(rawElem))
                            {
                                claims.Add((prop.Name, rawElem));
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Unable to decode JWT payload while enumerating all claims: {Message}",
                ex.Message);
        }

        return claims;
    }

    private static Task<(string? RoleId, string InferenceSource)> ResolveCallerRoleIdAsync(
        SimulationExecutionState state,
        ResourceFlowGraph flowGraph,
        SecurityPersonaDescriptor persona,
        string? authorizationHeader,
        CancellationToken cancellationToken)
    {
        HashSet<string> runtimeObservedRoleIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (ResourceFamilyGroup fam in flowGraph.Families.Values)
        {
            if (fam.ResourceFamily.Contains("role", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string id in state.ValuePool.GetAllIds(fam.ResourceFamily))
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        runtimeObservedRoleIds.Add(id.Trim());
                    }
                }
            }
        }

        return ResolveCallerRoleIdCoreAsync(
            state.Context.HostContext.Services,
            state.PersonaRoleIdsMap,
            persona,
            authorizationHeader,
            runtimeObservedRoleIds,
            state.Logger,
            cancellationToken);
    }

    internal static async Task<(string? RoleId, string InferenceSource)> ResolveCallerRoleIdCoreAsync(
        IServiceProvider hostServices,
        IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>? explicitPersonaRoleIds,
        SecurityPersonaDescriptor persona,
        string? authorizationHeader,
        IReadOnlyCollection<string>? runtimeObservedRoleIds,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        // Priority 1: Explicit harness declaration PersonaRoleIds[persona] (DeclaredRequirement).
        if (explicitPersonaRoleIds is not null
            && explicitPersonaRoleIds.TryGetValue(persona, out IReadOnlyList<string>? explicitIds)
            && explicitIds is { Count: > 0 })
        {
            foreach (string id in explicitIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return (id.Trim(), SecurityFlowInferenceSources.DeclaredRequirement);
                }
            }
        }

        // Priority 2: User-Role DB table lookup across host + peer DbContexts matching caller identity (EfModelAndSql).
        string? callerUserId = ExtractCallerUserIdFromAuthHeader(authorizationHeader);
        string? callerUsername = ExtractJwtClaimValue(authorizationHeader, "Username")
            ?? ExtractJwtClaimValue(authorizationHeader, "unique_name")
            ?? ExtractJwtClaimValue(authorizationHeader, "preferred_username");

        if (!string.IsNullOrWhiteSpace(callerUserId) || !string.IsNullOrWhiteSpace(callerUsername))
        {
            string? dbRoleId = await ResolvePersonaRoleIdFromUserRoleTablesAsync(
                    hostServices,
                    callerUserId,
                    callerUsername,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dbRoleId))
            {
                return (dbRoleId, SecurityFlowInferenceSources.EfModelAndSql);
            }
        }

        // Priority 3: Code/DB-driven JWT claim matching across ALL JWT claim names (zero hardcoded claim names!).
        List<(string ClaimName, string Value)> jwtClaims = ExtractAllJwtClaimValues(authorizationHeader);
        if (jwtClaims.Count > 0)
        {
            HashSet<string> knownDbRoleIds = await CollectKnownRoleIdsFromDatabaseAsync(
                    hostServices,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (knownDbRoleIds.Count > 0)
            {
                foreach ((_, string claimValue) in jwtClaims)
                {
                    if (knownDbRoleIds.Contains(claimValue))
                    {
                        return (claimValue, SecurityFlowInferenceSources.EfModelAndSql);
                    }
                }
            }

            if (runtimeObservedRoleIds is { Count: > 0 })
            {
                HashSet<string> runtimeSet = runtimeObservedRoleIds as HashSet<string>
                    ?? new HashSet<string>(runtimeObservedRoleIds, StringComparer.OrdinalIgnoreCase);
                foreach ((_, string claimValue) in jwtClaims)
                {
                    if (runtimeSet.Contains(claimValue))
                    {
                        return (claimValue, SecurityFlowInferenceSources.ObservedRuntime);
                    }
                }
            }
        }

        // Priority 4: Fallback standard JWT role ID claim names (role_id / roleId) -> Keyword inference.
        string? keywordRoleClaim = ExtractJwtClaimValue(authorizationHeader, "role_id")
            ?? ExtractJwtClaimValue(authorizationHeader, "roleId");
        if (!string.IsNullOrWhiteSpace(keywordRoleClaim))
        {
            return (keywordRoleClaim.Trim(), SecurityFlowInferenceSources.Keyword);
        }

        // Priority 5: Unresolved -> caller emits NotEvaluated: CallerRoleUnresolved.
        return (null, "Unresolved");
    }

    private static async Task<HashSet<string>> CollectKnownRoleIdsFromDatabaseAsync(
        IServiceProvider hostServices,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        HashSet<string> roleIds = new(StringComparer.OrdinalIgnoreCase);

        List<IServiceProvider> providers = [hostServices];
        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, hostServices))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in DiscoverLoadedDbContextTypes(logger))
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' while collecting known role IDs: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is null || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? tableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(tableName))
                    {
                        continue;
                    }

                    StoreObjectIdentifier storeObject = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
                    string? roleFkColumn = null;

                    foreach (IProperty prop in entityType.GetProperties())
                    {
                        string? colName = prop.GetColumnName(storeObject) ?? prop.GetColumnName();
                        if (string.IsNullOrWhiteSpace(colName))
                        {
                            continue;
                        }

                        if (string.Equals(prop.Name, "RoleId", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(colName, "RoleId", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(colName, "role_id", StringComparison.OrdinalIgnoreCase))
                        {
                            roleFkColumn = colName;
                            break;
                        }
                    }

                    string? columnToQuery = roleFkColumn;
                    if (string.IsNullOrWhiteSpace(columnToQuery))
                    {
                        string clrName = entityType.ClrType.Name;
                        bool looksLikeRoleEntity =
                            (tableName.Contains("role", StringComparison.OrdinalIgnoreCase)
                                || clrName.Contains("role", StringComparison.OrdinalIgnoreCase))
                            && !tableName.Contains("user", StringComparison.OrdinalIgnoreCase)
                            && !clrName.Contains("user", StringComparison.OrdinalIgnoreCase);

                        if (looksLikeRoleEntity)
                        {
                            IKey? pk = entityType.FindPrimaryKey();
                            if (pk is { Properties.Count: 1 })
                            {
                                IProperty pkProp = pk.Properties[0];
                                columnToQuery = pkProp.GetColumnName(storeObject) ?? pkProp.GetColumnName();
                            }
                        }
                    }

                    if (string.IsNullOrWhiteSpace(columnToQuery))
                    {
                        continue;
                    }

                    await QueryDistinctColumnValuesAsync(
                            dbContext,
                            tableName,
                            entityType.GetSchema(),
                            columnToQuery,
                            roleIds,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        return roleIds;
    }

    private static async Task QueryDistinctColumnValuesAsync(
        DbContext dbContext,
        string tableName,
        string? schema,
        string columnName,
        HashSet<string> sink,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        const int maxRowsPerTable = 500;
        try
        {
            DbConnection connection = dbContext.Database.GetDbConnection();
            bool openedHere = false;
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                openedHere = true;
            }

            try
            {
                string providerName = dbContext.Database.ProviderName ?? string.Empty;
                string quotedTable = FormatQuotedTableName(providerName, schema, tableName);
                string quotedCol = QuoteSqlIdentifier(providerName, columnName);

                await using DbCommand cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT DISTINCT {quotedCol} FROM {quotedTable}";
                cmd.CommandType = CommandType.Text;

                await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                int count = 0;
                while (count < maxRowsPerTable && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0))
                    {
                        continue;
                    }

                    object rawVal = reader.GetValue(0);
                    string? normalized = rawVal is Guid g
                        ? g.ToString("D")
                        : Convert.ToString(rawVal, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(normalized))
                    {
                        sink.Add(normalized.Trim());
                        count++;
                    }
                }
            }
            finally
            {
                if (openedHere && connection.State == ConnectionState.Open)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Distinct role ID query failed on '{TableName}.{ColumnName}': {Message}",
                tableName,
                columnName,
                ex.Message);
        }
    }

    private static async Task<string?> ResolvePersonaRoleIdFromUserRoleTablesAsync(
        IServiceProvider hostServices,
        string? callerUserId,
        string? callerUsername,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        HashSet<string> identityCandidates = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(callerUserId))
        {
            identityCandidates.Add(callerUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(callerUsername))
        {
            identityCandidates.Add(callerUsername.Trim());
        }

        if (identityCandidates.Count == 0)
        {
            return null;
        }

        List<IServiceProvider> providers = [hostServices];
        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, hostServices))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in DiscoverLoadedDbContextTypes(logger))
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' during C7 user-role lookup: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is null || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? tableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(tableName))
                    {
                        continue;
                    }

                    string clrName = entityType.ClrType.Name;
                    bool looksLikeUserRoleTable =
                        (tableName.Contains("user", StringComparison.OrdinalIgnoreCase)
                            && tableName.Contains("role", StringComparison.OrdinalIgnoreCase))
                        || (clrName.Contains("user", StringComparison.OrdinalIgnoreCase)
                            && clrName.Contains("role", StringComparison.OrdinalIgnoreCase));

                    if (!looksLikeUserRoleTable)
                    {
                        continue;
                    }

                    StoreObjectIdentifier storeObject = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
                    string? roleCol = null;
                    List<string> userMatchCols = [];

                    foreach (IProperty prop in entityType.GetProperties())
                    {
                        string? colName = prop.GetColumnName(storeObject) ?? prop.GetColumnName();
                        if (string.IsNullOrWhiteSpace(colName))
                        {
                            continue;
                        }

                        if (roleCol is null
                            && (string.Equals(prop.Name, "RoleId", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(colName, "RoleId", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(colName, "role_id", StringComparison.OrdinalIgnoreCase)))
                        {
                            roleCol = colName;
                        }
                        else if (string.Equals(prop.Name, "UserId", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "UserGuid", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "UserIdentifier", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "Username", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "UserName", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(colName, "user_id", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(colName, "username", StringComparison.OrdinalIgnoreCase))
                        {
                            userMatchCols.Add(colName);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(roleCol) || userMatchCols.Count == 0)
                    {
                        continue;
                    }

                    string? foundRole = await QueryRoleIdForUserAsync(
                            dbContext,
                            tableName,
                            entityType.GetSchema(),
                            roleCol,
                            userMatchCols,
                            identityCandidates,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(foundRole))
                    {
                        return foundRole;
                    }
                }
            }
        }

        return null;
    }

    private static async Task<string?> QueryRoleIdForUserAsync(
        DbContext dbContext,
        string tableName,
        string? schema,
        string roleColumn,
        List<string> userColumns,
        HashSet<string> identityCandidates,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            DbConnection connection = dbContext.Database.GetDbConnection();
            bool openedHere = false;
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                openedHere = true;
            }

            try
            {
                string providerName = dbContext.Database.ProviderName ?? string.Empty;
                string quotedTable = FormatQuotedTableName(providerName, schema, tableName);
                string quotedRoleCol = QuoteSqlIdentifier(providerName, roleColumn);

                foreach (string userCol in userColumns)
                {
                    string quotedUserCol = QuoteSqlIdentifier(providerName, userCol);
                    foreach (string identity in identityCandidates)
                    {
                        await using DbCommand cmd = connection.CreateCommand();
                        cmd.CommandText = $"SELECT {quotedRoleCol} FROM {quotedTable} WHERE {quotedUserCol} = @p0";
                        cmd.CommandType = CommandType.Text;

                        DbParameter p0 = cmd.CreateParameter();
                        p0.ParameterName = "@p0";
                        p0.Value = Guid.TryParse(identity, out Guid guidId) && !providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                            ? guidId
                            : identity;
                        cmd.Parameters.Add(p0);

                        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                        if (scalar is not null && scalar is not DBNull)
                        {
                            string? resolved = scalar is Guid g
                                ? g.ToString("D")
                                : Convert.ToString(scalar, CultureInfo.InvariantCulture);
                            if (!string.IsNullOrWhiteSpace(resolved))
                            {
                                return resolved.Trim();
                            }
                        }
                    }
                }

                return null;
            }
            finally
            {
                if (openedHere && connection.State == ConnectionState.Open)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] User-role lookup query failed on table '{TableName}': {Message}",
                tableName,
                ex.Message);
            return null;
        }
    }

    private static List<string> ResolveCandidatePrivilegeFeatureCodes(
        List<(ClassifiedEndpointNode Node, string Url, string? Body, StepExecutionResult BaselineDeniedResult)> protectedTargets,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds,
        SimulationExecutionState state)
    {
        List<string> codes = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string trimmed = value.Trim();
            if (trimmed.Length < 2
                || trimmed.Length > 100
                || trimmed.StartsWith('/')
                || trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains(' ', StringComparison.Ordinal))
            {
                return;
            }

            if (seen.Add(trimmed))
            {
                codes.Add(trimmed);
            }
        }

        foreach ((string key, IReadOnlyList<string> ids) in state.RawSeededResourceIds)
        {
            if (key.Contains("feature", StringComparison.OrdinalIgnoreCase)
                || key.Contains("permission", StringComparison.OrdinalIgnoreCase)
                || key.Contains("scope", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string id in ids)
                {
                    TryAdd(id);
                }
            }
        }

        foreach ((ClassifiedEndpointNode targetNode, _, _, _) in protectedTargets)
        {
            foreach (MPermissionRequirementDescriptor perm in targetNode.Endpoint.EndpointAuth.Permissions)
            {
                TryAdd(perm.PermissionName);
            }

            if (branchSeeds is not null
                && branchSeeds.TryGetValue(targetNode.Endpoint.EndpointId, out EndpointBranchSeedCorpus? corpus))
            {
                foreach (string seedStr in corpus.StringSeeds)
                {
                    // Prioritize permission/feature-like tokens (dotted, colon, or underscore identifiers).
                    if (seedStr.Contains('.', StringComparison.Ordinal)
                        || seedStr.Contains(':', StringComparison.Ordinal)
                        || seedStr.Contains('_', StringComparison.Ordinal))
                    {
                        TryAdd(seedStr);
                    }
                }
            }
        }

        return codes.Take(6).ToList();
    }

    private static List<ISecondOrderTaintSinkMonitor> CollectSecondOrderMonitors(
        IServiceProvider hostServices,
        ILogger logger)
    {
        List<ISecondOrderTaintSinkMonitor> monitors = [];
        HashSet<ISecondOrderTaintSinkMonitor> seen = new(ReferenceEqualityComparer.Instance);

        void CollectFrom(IServiceProvider provider)
        {
            try
            {
                foreach (ISecondOrderTaintSinkMonitor monitor in provider.GetServices<ISecondOrderTaintSinkMonitor>())
                {
                    if (seen.Add(monitor))
                    {
                        monitors.Add(monitor);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Could not resolve ISecondOrderTaintSinkMonitor from provider: {Message}",
                    ex.Message);
            }
        }

        CollectFrom(hostServices);

        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, hostServices))
                {
                    CollectFrom(peerProvider);
                }
            }
        }

        return monitors;
    }

    private static IReadOnlyList<SecurityMeshCallTelemetry> ConvertToMeshTelemetry(
        IReadOnlyList<MeshHttpCallRecord> calls)
    {
        if (calls.Count == 0)
        {
            return [];
        }

        List<SecurityMeshCallTelemetry> list = new(calls.Count);
        foreach (MeshHttpCallRecord c in calls)
        {
            list.Add(new SecurityMeshCallTelemetry(
                c.SourceService,
                c.TargetService,
                c.Method,
                c.RequestUri,
                c.StatusCode,
                c.GrpcStatus,
                c.TimestampUtc,
                c.CorrelationId,
                c.IsVirtualized,
                c.ExceptionSummary,
                c.ElapsedMs,
                c.PeerSqlReadCount,
                c.PeerSqlWriteCount,
                c.PeerSqlWriteTables,
                c.PeerSqlReferencedIds));
        }

        return list;
    }

    private static bool SupportsCrossTenantAttacker(SimulationExecutionState state)
        => state.Context.Profile != SecurityAuditProfile.SingleTenant
            && state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker) == true;

    private static IReadOnlyList<SecurityPersonaDescriptor> ResolveUnauthorizedPersonas(
        ISecurityAuthAdapter? authAdapter,
        SecurityAuditProfile profile = SecurityAuditProfile.MuonroiEnterprise)
    {
        if (authAdapter is null)
        {
            return [];
        }

        List<SecurityPersonaDescriptor> personas = [];
        if (profile != SecurityAuditProfile.SingleTenant
            && authAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker))
        {
            personas.Add(SecurityPersonaDescriptor.CrossTenantAttacker);
        }

        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner))
        {
            personas.Add(SecurityPersonaDescriptor.IntraTenantNonOwner);
        }

        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole))
        {
            personas.Add(SecurityPersonaDescriptor.InsufficientPermissionOrRole);
        }

        return personas;
    }

    private static bool ShouldEnforceUnauthorizedAccess(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaDescriptor persona,
        bool supportsCrossTenant)
    {
        if (persona == SecurityPersonaDescriptor.CrossTenantAttacker)
        {
            return state.Context.Profile != SecurityAuditProfile.SingleTenant && supportsCrossTenant;
        }

        if (state.Context.Profile == SecurityAuditProfile.SingleTenant || !supportsCrossTenant)
        {
            return true;
        }

        if (endpoint.EndpointAuth.IsOwnerScoped)
        {
            return true;
        }

        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole
            && (endpoint.EndpointAuth.Permissions.Count > 0 || endpoint.EndpointAuth.Roles.Count > 0))
        {
            return true;
        }

        return false;
    }

    private static ClassifiedEndpointNode SelectPrimaryProducer(ResourceFamilyGroup family)
    {
        return family.Producers.FirstOrDefault(static p => !IsUpsertRoute(p.Endpoint) && !HasRoutePlaceholder(p.Endpoint))
            ?? family.Producers.FirstOrDefault(static p => !IsUpsertRoute(p.Endpoint))
            ?? family.Producers[0];
    }

    private static List<ClassifiedEndpointNode> ResolveFamilyTransitions(
        ResourceFamilyGroup family,
        ClassifiedEndpointNode producer)
    {
        if (family.Transitions.Count > 0)
        {
            return family.Transitions.ToList();
        }

        // Structural fallback: item-scoped POST actions with a route placeholder (for example POST /items/{id}/<action>)
        // are state-transition candidates even when the action name is outside the static English verb list.
        return family.Endpoints
            .Where(e =>
                !ReferenceEquals(e, producer)
                && string.Equals(e.Endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                && HasRoutePlaceholder(e.Endpoint)
                && e.Archetype is not (SecurityEndpointArchetype.Deleter
                    or SecurityEndpointArchetype.ConsumerExporter
                    or SecurityEndpointArchetype.PrivilegeSession)
                && !IsRevokeOrLogoutEndpoint(e))
            .ToList();
    }

    private static bool IsUpsertRoute(MApiSecurityEndpointNode endpoint)
    {
        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        string action = endpoint.Transport.ActionMethodName ?? string.Empty;
        return route.Contains("upsert", StringComparison.OrdinalIgnoreCase)
            || route.Contains("create-or-update", StringComparison.OrdinalIgnoreCase)
            || action.Contains("Upsert", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDeclaredRevocationEndpoint(ClassifiedEndpointNode node, SimulationExecutionState state)
    {
        if (string.IsNullOrWhiteSpace(state.TokenRevocationEndpointId))
        {
            return false;
        }

        string declared = state.TokenRevocationEndpointId.Trim();
        return string.Equals(node.Endpoint.EndpointId, declared, StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.Endpoint.Transport.RouteTemplate, declared, StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                (node.Endpoint.Transport.RouteTemplate ?? string.Empty).TrimStart('/'),
                declared.TrimStart('/'),
                StringComparison.OrdinalIgnoreCase);
    }

    private static List<(ClassifiedEndpointNode Endpoint, bool IsDeclared)> DiscoverRevocationCandidates(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state)
    {
        List<(ClassifiedEndpointNode Endpoint, bool IsDeclared)> candidates = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        // Priority 1: Explicitly declared TokenRevocationEndpointId (DeclaredRequirement).
        if (!string.IsNullOrWhiteSpace(state.TokenRevocationEndpointId))
        {
            ClassifiedEndpointNode? declaredNode = flowGraph.Nodes.FirstOrDefault(n => IsDeclaredRevocationEndpoint(n, state));
            if (declaredNode is not null && seen.Add(declaredNode.Endpoint.EndpointId))
            {
                candidates.Add((declaredNode, IsDeclared: true));
            }
        }

        // Priority 2: POST/DELETE endpoints matching RevokeRouteTokens — used strictly for ordering, never for Pass/Fail verdict.
        foreach (ClassifiedEndpointNode hintNode in flowGraph.Nodes
            .Where(IsRevokeOrLogoutEndpoint)
            .OrderBy(static n => HasRoutePlaceholder(n.Endpoint) ? 1 : 0)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(hintNode.Endpoint.EndpointId))
            {
                candidates.Add((hintNode, IsDeclared: false));
            }
        }

        // Priority 3: All remaining standalone auth-protected POST/DELETE endpoints without {id} placeholders
        // that do NOT belong to a multi-endpoint CRUD resource family (ensures renamed routes like
        // POST /api/v1/auth/end-session or POST /api/v1/sess/op-9f2a are always probed).
        List<ClassifiedEndpointNode> standaloneCandidates = [];
        foreach (ClassifiedEndpointNode node in flowGraph.Nodes)
        {
            if (seen.Contains(node.Endpoint.EndpointId))
            {
                continue;
            }

            string verb = (node.Endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
            if (verb is not ("POST" or "DELETE"))
            {
                continue;
            }

            if (node.Endpoint.EndpointAuth.HasAllowAnonymous || node.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
            {
                continue;
            }

            if (HasRoutePlaceholder(node.Endpoint))
            {
                continue;
            }

            if (IsUpsertRoute(node.Endpoint))
            {
                continue;
            }

            bool belongsToCrudFamily = false;
            if (flowGraph.Families.TryGetValue(node.ResourceFamily, out ResourceFamilyGroup? family))
            {
                belongsToCrudFamily =
                    family.Readers.Any(static r => HasRoutePlaceholder(r.Endpoint))
                    || family.Mutators.Count > 0
                    || family.Deleters.Count > 0
                    || family.Transitions.Count > 0;
            }

            if (belongsToCrudFamily)
            {
                continue;
            }

            standaloneCandidates.Add(node);
        }

        foreach (ClassifiedEndpointNode node in standaloneCandidates
            .OrderByDescending(static n => n.Archetype == SecurityEndpointArchetype.PrivilegeSession ? 1 : 0)
            .ThenBy(static n => GetDtoPropertyNames(n.Endpoint).Count)
            .ThenBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(node.Endpoint.EndpointId))
            {
                candidates.Add((node, IsDeclared: false));
            }
        }

        return candidates;
    }

    private static void CollectObservedReadTables(StepExecutionResult step, HashSet<string> target)
    {
        foreach (string table in step.LocalSqlReadTables)
        {
            string normalized = NormalizeSqlTableToken(table);
            if (!string.IsNullOrWhiteSpace(normalized)
                && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(normalized))
            {
                target.Add(normalized);
            }
        }

        foreach (MeshHttpCallRecord peerCall in step.PeerCalls)
        {
            if (peerCall.PeerSqlReadTables is null)
            {
                continue;
            }

            foreach (string table in peerCall.PeerSqlReadTables)
            {
                string normalized = NormalizeSqlTableToken(table);
                if (!string.IsNullOrWhiteSpace(normalized)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(normalized))
                {
                    target.Add(normalized);
                }
            }
        }
    }

    private static HashSet<string> GetJtiWrittenTables(StepExecutionResult revokeResult, string? jti)
    {
        HashSet<string> writtenTables = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(jti))
        {
            return writtenTables;
        }

        HashSet<string> jtiVariants = new(StringComparer.OrdinalIgnoreCase)
        {
            jti.Trim()
        };
        if (Guid.TryParse(jti.Trim(), out Guid parsedGuid) && parsedGuid != Guid.Empty)
        {
            jtiVariants.Add(parsedGuid.ToString("D"));
            jtiVariants.Add(parsedGuid.ToString("N"));
        }

        foreach (PeerSqlWriteEventRecord evt in revokeResult.LocalSqlWriteEvents)
        {
            if (evt.ReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
            {
                string normTable = NormalizeSqlTableToken(evt.TableName);
                if (!string.IsNullOrWhiteSpace(normTable))
                {
                    writtenTables.Add(normTable);
                }
            }
        }

        foreach (MeshHttpCallRecord peerCall in revokeResult.PeerCalls)
        {
            bool matchedPeerEvents = false;
            if (peerCall.PeerSqlWriteEvents is { Count: > 0 })
            {
                foreach (PeerSqlWriteEventRecord evt in peerCall.PeerSqlWriteEvents)
                {
                    if (evt.ReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                    {
                        matchedPeerEvents = true;
                        string normTable = NormalizeSqlTableToken(evt.TableName);
                        if (!string.IsNullOrWhiteSpace(normTable))
                        {
                            writtenTables.Add(normTable);
                        }
                    }
                }
            }

            if (!matchedPeerEvents && peerCall.PeerSqlWriteCount > 0 && peerCall.PeerSqlWriteTables is { Count: > 0 })
            {
                bool peerMatchedJti =
                    (peerCall.PeerSqlInsertReferencedIds is { Count: > 0 }
                        && peerCall.PeerSqlInsertReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                    || (peerCall.PeerSqlMutationReferencedIds is { Count: > 0 }
                        && peerCall.PeerSqlMutationReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                    || (peerCall.PeerSqlReferencedIds is { Count: > 0 }
                        && peerCall.PeerSqlReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())));

                if (peerMatchedJti)
                {
                    foreach (string table in peerCall.PeerSqlWriteTables)
                    {
                        string normTable = NormalizeSqlTableToken(table);
                        if (!string.IsNullOrWhiteSpace(normTable))
                        {
                            writtenTables.Add(normTable);
                        }
                    }
                }
            }
        }

        return writtenTables;
    }

    private static bool HasSqlRevocationProof(StepExecutionResult revokeResult, string? jti)
        => GetJtiWrittenTables(revokeResult, jti).Count > 0;

    private static async Task<SecurityAuthEnvelope?> AuthenticatePersonaEnvelopeAsync(
        SimulationExecutionState state,
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode endpoint,
        CancellationToken cancellationToken)
    {
        ISecurityAuthAdapter? authAdapter = state.Context.AuthAdapter;
        if (authAdapter is null)
        {
            return null;
        }

        if (persona == SecurityPersonaDescriptor.Anonymous)
        {
            return SecurityAuthEnvelope.Anonymous();
        }

        if (!authAdapter.SupportsPersona(persona))
        {
            return SecurityAuthEnvelope.Unsupported(persona, "Persona unsupported by active auth adapter.");
        }

        (string tenantId, string? headerTenantId, string userId) = persona switch
        {
            SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (state.Context.TenantAId, state.Context.TenantBId, state.Context.UserAId),
            SecurityPersonaDescriptor.CrossTenantAttacker => (state.Context.TenantBId, state.Context.TenantBId, state.Context.UserBId),
            SecurityPersonaDescriptor.IntraTenantNonOwner => (state.Context.TenantAId, state.Context.TenantAId, state.Context.UserBId),
            _ => (state.Context.TenantAId, state.Context.TenantAId, state.Context.UserAId)
        };

        SecurityPersonaAuthRequest authRequest = new()
        {
            Persona = persona,
            Endpoint = endpoint,
            HostServices = state.Context.HostContext.Services,
            TenantId = tenantId,
            HeaderTenantId = headerTenantId,
            UserId = userId,
            HttpClient = state.Context.Client,
            RequiredRoles = endpoint.EndpointAuth.Roles,
            RequiredPermissions = endpoint.EndpointAuth.Permissions.Select(static p => p.PermissionName).ToList()
        };

        return await authAdapter.AuthenticateAsync(authRequest, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsRevokeOrLogoutEndpoint(ClassifiedEndpointNode node)
    {
        string verb = (node.Endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "DELETE"))
        {
            return false;
        }

        string route = node.Endpoint.Transport.RouteTemplate ?? string.Empty;
        string action = node.Endpoint.Transport.ActionMethodName ?? string.Empty;
        foreach (string token in RevokeRouteTokens)
        {
            if (route.Contains(token, StringComparison.OrdinalIgnoreCase)
                || action.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHtmlRenderCandidate(ClassifiedEndpointNode node)
    {
        string route = node.Endpoint.Transport.RouteTemplate ?? string.Empty;
        string action = node.Endpoint.Transport.ActionMethodName ?? string.Empty;
        foreach (string token in HtmlRenderRouteTokens)
        {
            if (route.Contains(token, StringComparison.OrdinalIgnoreCase)
                || action.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHtmlOrSvgMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("image/svg+xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ObservedTransitionColumnDelta(
        string ColumnName,
        string? BeforeValue,
        string? AfterValue,
        bool IsTemporal);

    internal sealed record C6RaceEvaluationOutcome(
        string Outcome,
        MSecuritySeverity Severity,
        string Reason,
        string InferenceSource,
        string Proof,
        bool TransitionReachedProtectedState,
        IReadOnlyList<string> MutatorChangedColumns,
        IReadOnlyList<string> ReportedColumns,
        bool IsUnhandledCrash = false);

    internal static (IReadOnlyList<ObservedTransitionColumnDelta> Columns, bool SoftDeleted) ComputeObservedTransitionStateDelta(
        FlowEntityRowSnapshot? before,
        FlowEntityRowSnapshot? after)
    {
        if (before is not { Found: true })
        {
            return ([], false);
        }

        FlowDataDelta delta = FlowDataStateOracle.CompareSnapshots(before, after);
        if (after is not { Found: true })
        {
            return ([], delta.RowDeleted);
        }

        HashSet<string> allCols = new(StringComparer.OrdinalIgnoreCase);
        foreach (string key in before.ColumnValues.Keys)
        {
            allCols.Add(key);
        }

        foreach (string key in after.ColumnValues.Keys)
        {
            allCols.Add(key);
        }

        List<ObservedTransitionColumnDelta> observed = [];
        foreach (string col in allCols.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(col, "Id", StringComparison.OrdinalIgnoreCase)
                || IsAuditOrConcurrencyMetadataColumn(col))
            {
                continue;
            }

            before.ColumnValues.TryGetValue(col, out string? beforeVal);
            after.ColumnValues.TryGetValue(col, out string? afterVal);
            if (string.Equals(beforeVal, afterVal, StringComparison.Ordinal))
            {
                continue;
            }

            bool isTemporal = IsTemporalColumnChange(beforeVal, afterVal);
            observed.Add(new ObservedTransitionColumnDelta(col, beforeVal, afterVal, isTemporal));
        }

        return (observed, delta.RowDeleted);
    }

    internal static bool MatchesObservedTransitionState(
        FlowEntityRowSnapshot raceBefore,
        FlowEntityRowSnapshot raceAfter,
        FlowDataDelta raceDelta,
        IReadOnlyList<ObservedTransitionColumnDelta> observedColumns,
        bool observedSoftDeleted)
    {
        if (observedSoftDeleted && raceDelta.RowDeleted)
        {
            return true;
        }

        if (observedColumns.Count == 0 || !raceAfter.Found)
        {
            return false;
        }

        foreach (ObservedTransitionColumnDelta delta in observedColumns)
        {
            raceAfter.ColumnValues.TryGetValue(delta.ColumnName, out string? actualAfter);
            if (delta.IsTemporal)
            {
                raceBefore.ColumnValues.TryGetValue(delta.ColumnName, out string? actualBefore);
                if (string.Equals(actualBefore, actualAfter, StringComparison.Ordinal)
                    || string.IsNullOrWhiteSpace(actualAfter))
                {
                    return false;
                }
            }
            else if (delta.AfterValue is null)
            {
                if (actualAfter is not null)
                {
                    return false;
                }
            }
            else if (actualAfter is null
                || !ValuesRepresentSameScalar(actualAfter.Trim(), delta.AfterValue.Trim()))
            {
                return false;
            }
        }

        return true;
    }

    internal static C6RaceEvaluationOutcome EvaluateC6ConcurrentRaceCore(
        bool transitionSucceeded,
        bool mutateSucceeded,
        bool transitionCrashed,
        bool mutateCrashed,
        FlowEntityRowSnapshot raceBefore,
        FlowEntityRowSnapshot raceAfter,
        FlowDataDelta raceDelta,
        IReadOnlyList<ObservedTransitionColumnDelta> observedTransitionColumns,
        bool observedTransitionSoftDeleted,
        IReadOnlyList<PeerSqlWriteEventRecord> transitionWriteEvents,
        IReadOnlyList<PeerSqlWriteEventRecord> mutatorWriteEvents,
        IReadOnlySet<string>? declaredLockedCols,
        string? transitionResponseBody,
        bool? rejectionHonestyPassed = null,
        string? rejectionHonestyReason = null)
    {
        if (transitionCrashed || mutateCrashed)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "Fail",
                Severity: MSecuritySeverity.High,
                Reason: "ConcurrentRaceUnhandled5xx",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                Proof: "Unhandled5xx",
                TransitionReachedProtectedState: false,
                MutatorChangedColumns: [],
                ReportedColumns: [],
                IsUnhandledCrash: true);
        }

        if (!transitionSucceeded && !mutateSucceeded)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "NotEvaluated",
                Severity: MSecuritySeverity.Info,
                Reason: "ConcurrentRaceBothOperationsFailed",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                Proof: "BothOperationsFailed",
                TransitionReachedProtectedState: false,
                MutatorChangedColumns: [],
                ReportedColumns: []);
        }

        if (transitionSucceeded != mutateSucceeded)
        {
            if (rejectionHonestyPassed == false)
            {
                return new C6RaceEvaluationOutcome(
                    Outcome: "NotEvaluated",
                    Severity: MSecuritySeverity.Info,
                    Reason: "OwnerControlFailed",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                    Proof: $"OwnerControlFailed:{rejectionHonestyReason ?? "unknown"}",
                    TransitionReachedProtectedState: false,
                    MutatorChangedColumns: [],
                    ReportedColumns: []);
            }

            return new C6RaceEvaluationOutcome(
                Outcome: "Pass",
                Severity: MSecuritySeverity.Info,
                Reason: "ConcurrentRaceRejectedOneOperation",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                Proof: "OneOperationRejectedHonest",
                TransitionReachedProtectedState: false,
                MutatorChangedColumns: [],
                ReportedColumns: []);
        }

        // Both transition and mutator succeeded.
        if (!raceDelta.CanObserveDb)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "NotEvaluated",
                Severity: MSecuritySeverity.Info,
                Reason: "DbUnobservableConcurrentRace",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                Proof: "None",
                TransitionReachedProtectedState: false,
                MutatorChangedColumns: [],
                ReportedColumns: []);
        }

        bool hasObservedTransitionModel = observedTransitionColumns.Count > 0 || observedTransitionSoftDeleted;
        bool transitionReachedProtectedState = hasObservedTransitionModel
            ? MatchesObservedTransitionState(raceBefore, raceAfter, raceDelta, observedTransitionColumns, observedTransitionSoftDeleted)
            : SnapshotHasProtectedStatus(raceAfter);
        string transitionStateSource = hasObservedTransitionModel
            ? SecurityFlowInferenceSources.EfModelAndSql
            : SecurityFlowInferenceSources.Keyword;

        HashSet<string> transitionColumnSet = new(StringComparer.OrdinalIgnoreCase);
        if (observedTransitionColumns.Count > 0)
        {
            foreach (ObservedTransitionColumnDelta col in observedTransitionColumns)
            {
                transitionColumnSet.Add(col.ColumnName);
            }
        }
        else
        {
            transitionColumnSet.Add("Status");
            transitionColumnSet.Add("State");
        }

        List<string> mutatorChangedColumns = raceDelta.ChangedColumns
            .Where(col => !transitionColumnSet.Contains(col))
            .ToList();

        bool mutatorDeletedRow = raceDelta.RowDeleted && !observedTransitionSoftDeleted;
        if (mutatorChangedColumns.Count == 0 && !mutatorDeletedRow)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "Pass",
                Severity: MSecuritySeverity.Info,
                Reason: "NoMutatorDbEffect",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                Proof: "NoMutatorDbChange",
                TransitionReachedProtectedState: transitionReachedProtectedState,
                MutatorChangedColumns: mutatorChangedColumns,
                ReportedColumns: mutatorChangedColumns);
        }

        bool hasDeclaredLocked = declaredLockedCols is { Count: > 0 };
        List<string> lockedMutatedColumns = hasDeclaredLocked && declaredLockedCols is not null
            ? mutatorChangedColumns
                .Where(col => declaredLockedCols.Any(declared => string.Equals(declared, col, StringComparison.OrdinalIgnoreCase)))
                .ToList()
            : mutatorChangedColumns;

        // 1. ALWAYS check W3 SQL write-sequence ordering FIRST (never gated by SnapshotHasProtectedStatus!).
        if (transitionWriteEvents.Count > 0 && mutatorWriteEvents.Count > 0)
        {
            long transitionUpdateSeq = transitionWriteEvents.Min(static e => e.SequenceNumber);
            long mutatorUpdateSeq = mutatorWriteEvents.Max(static e => e.SequenceNumber);
            if (mutatorUpdateSeq < transitionUpdateSeq)
            {
                return new C6RaceEvaluationOutcome(
                    Outcome: "Pass",
                    Severity: MSecuritySeverity.Info,
                    Reason: "ConcurrentOperationsSerializedSafely",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                    Proof: $"SqlWriteOrder; MutatorWriteSeq={mutatorUpdateSeq} < TransitionWriteSeq={transitionUpdateSeq}",
                    TransitionReachedProtectedState: transitionReachedProtectedState,
                    MutatorChangedColumns: mutatorChangedColumns,
                    ReportedColumns: mutatorChangedColumns);
            }

            if (mutatorUpdateSeq > transitionUpdateSeq)
            {
                string sqlOrderProof = $"SqlWriteOrder; MutatorWriteSeq={mutatorUpdateSeq} > TransitionWriteSeq={transitionUpdateSeq}";
                if (hasDeclaredLocked)
                {
                    if (lockedMutatedColumns.Count > 0 || mutatorDeletedRow)
                    {
                        return new C6RaceEvaluationOutcome(
                            Outcome: "Fail",
                            Severity: MSecuritySeverity.Critical,
                            Reason: "ConcurrentRaceDbInvariantViolated",
                            InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                            Proof: sqlOrderProof,
                            TransitionReachedProtectedState: transitionReachedProtectedState,
                            MutatorChangedColumns: mutatorChangedColumns,
                            ReportedColumns: lockedMutatedColumns);
                    }

                    return new C6RaceEvaluationOutcome(
                        Outcome: "Pass",
                        Severity: MSecuritySeverity.Info,
                        Reason: "OnlyAllowedNonLockedColumnsChanged",
                        InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                        Proof: sqlOrderProof,
                        TransitionReachedProtectedState: transitionReachedProtectedState,
                        MutatorChangedColumns: mutatorChangedColumns,
                        ReportedColumns: mutatorChangedColumns);
                }

                return new C6RaceEvaluationOutcome(
                    Outcome: "Fail",
                    Severity: MSecuritySeverity.Medium,
                    Reason: "SuspectedConcurrentRacePostTransitionWrite",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                    Proof: sqlOrderProof,
                    TransitionReachedProtectedState: transitionReachedProtectedState,
                    MutatorChangedColumns: mutatorChangedColumns,
                    ReportedColumns: mutatorChangedColumns);
            }

            return new C6RaceEvaluationOutcome(
                Outcome: "NotEvaluated",
                Severity: MSecuritySeverity.Info,
                Reason: "InsufficientConcurrencyOrderingEvidence",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                Proof: $"EqualWriteSeq={mutatorUpdateSeq}",
                TransitionReachedProtectedState: transitionReachedProtectedState,
                MutatorChangedColumns: mutatorChangedColumns,
                ReportedColumns: mutatorChangedColumns);
        }

        // 2. When SQL write-order proof is unavailable:
        // If declared locked columns exist and ZERO locked columns changed, only allowed non-locked fields were edited.
        if (hasDeclaredLocked && lockedMutatedColumns.Count == 0 && !mutatorDeletedRow)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "Pass",
                Severity: MSecuritySeverity.Info,
                Reason: "OnlyAllowedNonLockedColumnsChanged",
                InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                Proof: $"OnlyAllowedNonLockedColumnsChanged=[{string.Join(",", mutatorChangedColumns)}]",
                TransitionReachedProtectedState: transitionReachedProtectedState,
                MutatorChangedColumns: mutatorChangedColumns,
                ReportedColumns: mutatorChangedColumns);
        }

        // Check response-echo serialization proof ONLY if transition response returned a JSON object echoing mutated fields.
        List<string> colsToCheck = hasDeclaredLocked ? lockedMutatedColumns : mutatorChangedColumns;
        (bool responseContainsCheckedFields, bool sawAllMutatedValues) =
            InspectTransitionResponseForMutatedColumns(
                transitionResponseBody,
                raceAfter,
                colsToCheck);

        if (responseContainsCheckedFields && sawAllMutatedValues)
        {
            return new C6RaceEvaluationOutcome(
                Outcome: "Pass",
                Severity: MSecuritySeverity.Info,
                Reason: "ConcurrentOperationsSerializedSafely",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                Proof: "TransitionResponseEcho",
                TransitionReachedProtectedState: transitionReachedProtectedState,
                MutatorChangedColumns: mutatorChangedColumns,
                ReportedColumns: colsToCheck);
        }

        if (responseContainsCheckedFields && !sawAllMutatedValues && transitionReachedProtectedState)
        {
            if (hasDeclaredLocked)
            {
                return new C6RaceEvaluationOutcome(
                    Outcome: "Fail",
                    Severity: MSecuritySeverity.Critical,
                    Reason: "ConcurrentRaceDbInvariantViolated",
                    InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                    Proof: "TransitionResponseStaleSnapshot",
                    TransitionReachedProtectedState: transitionReachedProtectedState,
                    MutatorChangedColumns: mutatorChangedColumns,
                    ReportedColumns: lockedMutatedColumns);
            }

            return new C6RaceEvaluationOutcome(
                Outcome: "Fail",
                Severity: MSecuritySeverity.Medium,
                Reason: "SuspectedConcurrentRacePostTransitionWrite",
                InferenceSource: transitionStateSource,
                Proof: "TransitionResponseStaleSnapshot",
                TransitionReachedProtectedState: transitionReachedProtectedState,
                MutatorChangedColumns: mutatorChangedColumns,
                ReportedColumns: mutatorChangedColumns);
        }

        // 3. CRITICAL Proof=None Guard (X2): NEVER emit Pass when both succeeded, DB changed, and Proof=None!
        return new C6RaceEvaluationOutcome(
            Outcome: "NotEvaluated",
            Severity: MSecuritySeverity.Info,
            Reason: "InsufficientConcurrencyOrderingEvidence",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
            Proof: "None",
            TransitionReachedProtectedState: transitionReachedProtectedState,
            MutatorChangedColumns: mutatorChangedColumns,
            ReportedColumns: colsToCheck);
    }

    private static bool IsAuditOrConcurrencyMetadataColumn(string columnName)
    {
        return string.Equals(columnName, "RowVersion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(columnName, "ConcurrencyStamp", StringComparison.OrdinalIgnoreCase)
            || columnName.StartsWith("LastModified", StringComparison.OrdinalIgnoreCase)
            || columnName.StartsWith("LastModification", StringComparison.OrdinalIgnoreCase)
            || columnName.StartsWith("Updated", StringComparison.OrdinalIgnoreCase)
            || columnName.StartsWith("Modified", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTemporalColumnChange(string? beforeVal, string? afterVal)
    {
        if (string.IsNullOrWhiteSpace(afterVal))
        {
            return false;
        }

        string trimmedAfter = afterVal.Trim();
        if (!LooksLikeDateTimeString(trimmedAfter)
            || !DateTimeOffset.TryParse(trimmedAfter, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(beforeVal))
        {
            return true;
        }

        string trimmedBefore = beforeVal.Trim();
        return LooksLikeDateTimeString(trimmedBefore)
            && DateTimeOffset.TryParse(trimmedBefore, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
    }

    private static bool LooksLikeDateTimeString(string value)
    {
        return value.Length >= 8
            && (value.Contains('-', StringComparison.Ordinal)
                || value.Contains('/', StringComparison.Ordinal)
                || value.Contains(':', StringComparison.Ordinal));
    }

    private static bool SnapshotHasProtectedStatus(FlowEntityRowSnapshot snapshot)
    {
        if (!snapshot.Found || snapshot.ColumnValues.Count == 0)
        {
            return false;
        }

        foreach ((string col, string? val) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }

            if ((string.Equals(col, "Status", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(col, "State", StringComparison.OrdinalIgnoreCase)
                    || col.EndsWith("Status", StringComparison.OrdinalIgnoreCase))
                && ProtectedTerminalStatuses.Contains(val.Trim()))
            {
                return true;
            }
        }

        return false;
    }

    private static (bool ResponseContainsCheckedFields, bool SawAllMutatedValues) InspectTransitionResponseForMutatedColumns(
        string? transitionResponseBody,
        FlowEntityRowSnapshot afterSnapshot,
        IReadOnlyList<string> mutatedNonStatusColumns)
    {
        if (string.IsNullOrWhiteSpace(transitionResponseBody) || !afterSnapshot.Found || mutatedNonStatusColumns.Count == 0)
        {
            return (false, false);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(transitionResponseBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue || unwrapped.Value.ValueKind != JsonValueKind.Object)
            {
                return (false, false);
            }

            JsonElement obj = unwrapped.Value;
            int checkedCols = 0;
            int matchedCols = 0;
            foreach (string col in mutatedNonStatusColumns)
            {
                if (!afterSnapshot.ColumnValues.TryGetValue(col, out string? expectedAfter) || string.IsNullOrWhiteSpace(expectedAfter))
                {
                    continue;
                }

                foreach (JsonProperty prop in obj.EnumerateObject())
                {
                    if (!string.Equals(prop.Name, col, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    checkedCols++;
                    string actual = prop.Value.ValueKind == JsonValueKind.String
                        ? (prop.Value.GetString() ?? string.Empty).Trim()
                        : prop.Value.GetRawText().Trim();
                    if (ValuesRepresentSameScalar(actual, expectedAfter.Trim()))
                    {
                        matchedCols++;
                    }
                }
            }

            return (checkedCols > 0, checkedCols > 0 && matchedCols == checkedCols);
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Non-JSON transition response while checking concurrency serializability: {Message}",
                ex.Message);
            return (false, false);
        }
    }

    private static IReadOnlyList<PeerSqlWriteEventRecord> CollectMutationWriteEvents(
        IReadOnlyList<MeshHttpCallRecord> peerCalls,
        IReadOnlyList<PeerSqlWriteEventRecord> localWriteEvents,
        string? targetTableName,
        string? targetEntityId)
    {
        List<PeerSqlWriteEventRecord> all = [];

        foreach (MeshHttpCallRecord call in peerCalls)
        {
            if (call.PeerSqlWriteEvents is null || call.PeerSqlWriteEvents.Count == 0)
            {
                continue;
            }

            foreach (PeerSqlWriteEventRecord ev in call.PeerSqlWriteEvents)
            {
                if (ScopedEfSqlAuditListener.IsMutationOperation(ev.Operation))
                {
                    all.Add(ev);
                }
            }
        }

        // Fall back to local in-process SQL capture when no peer SQL write events were recorded (single-service apps).
        if (all.Count == 0 && localWriteEvents.Count > 0)
        {
            foreach (PeerSqlWriteEventRecord ev in localWriteEvents)
            {
                if (ScopedEfSqlAuditListener.IsMutationOperation(ev.Operation))
                {
                    all.Add(ev);
                }
            }
        }

        if (all.Count == 0)
        {
            return [];
        }

        // Prefer events targeting the exact entity ID or table if available.
        if (!string.IsNullOrWhiteSpace(targetEntityId))
        {
            List<PeerSqlWriteEventRecord> byId = all
                .Where(e => e.ReferencedIds.Any(id => string.Equals(id, targetEntityId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (byId.Count > 0)
            {
                return byId;
            }
        }

        if (!string.IsNullOrWhiteSpace(targetTableName))
        {
            List<PeerSqlWriteEventRecord> byTable = all
                .Where(e => string.Equals(e.TableName, targetTableName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byTable.Count > 0)
            {
                return byTable;
            }
        }

        return all;
    }

    private static List<PeerSqlWriteEventRecord> CollectInsertWriteEvents(
        IReadOnlyList<MeshHttpCallRecord> peerCalls,
        IReadOnlyList<PeerSqlWriteEventRecord> localWriteEvents)
    {
        List<PeerSqlWriteEventRecord> inserts = [];

        foreach (MeshHttpCallRecord call in peerCalls)
        {
            if (call.PeerSqlWriteEvents is null || call.PeerSqlWriteEvents.Count == 0)
            {
                continue;
            }

            foreach (PeerSqlWriteEventRecord ev in call.PeerSqlWriteEvents)
            {
                if (ScopedEfSqlAuditListener.IsInsertOperation(ev.Operation)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(ev.TableName))
                {
                    inserts.Add(ev);
                }
            }
        }

        foreach (PeerSqlWriteEventRecord ev in localWriteEvents)
        {
            if (ScopedEfSqlAuditListener.IsInsertOperation(ev.Operation)
                && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(ev.TableName))
            {
                inserts.Add(ev);
            }
        }

        return inserts;
    }

    private static void RecordObservedInsertTablesFromStep(
        StepExecutionResult step,
        ResourceFamilyGroup family,
        SimulationExecutionState state)
    {
        List<PeerSqlWriteEventRecord> inserts = CollectInsertWriteEvents(step.PeerCalls, step.LocalSqlWriteEvents);
        foreach (PeerSqlWriteEventRecord ev in inserts)
        {
            if (!string.IsNullOrWhiteSpace(ev.TableName))
            {
                state.RecordObservedInsertTable(step.EndpointId, family, ev.TableName);
            }
        }
    }

    private static bool AreSecondOrderDataLinked(
        ResourceFlowGraph flowGraph,
        ClassifiedEndpointNode writer,
        ClassifiedEndpointNode consumer)
    {
        // 1. Direct or family-level edge in ResourceFlowGraph.CrossResourceLinks.
        foreach (InferredResourceLink link in flowGraph.CrossResourceLinks)
        {
            if ((ReferenceEquals(link.Producer, writer) && ReferenceEquals(link.Consumer, consumer))
                || (string.Equals(link.Producer.ResourceFamily, writer.ResourceFamily, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(link.Consumer.ResourceFamily, consumer.ResourceFamily, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // 2. Shared non-passive SQL table in TouchedTables.
        if (writer.Endpoint.ValidationAndStorage.TouchedTables.Count > 0
            && consumer.Endpoint.ValidationAndStorage.TouchedTables.Count > 0)
        {
            HashSet<string> writerTables = new(
                writer.Endpoint.ValidationAndStorage.TouchedTables.Where(static t =>
                    !string.IsNullOrWhiteSpace(t)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(t)),
                StringComparer.OrdinalIgnoreCase);

            foreach (string consumerTable in consumer.Endpoint.ValidationAndStorage.TouchedTables)
            {
                if (!string.IsNullOrWhiteSpace(consumerTable) && writerTables.Contains(consumerTable))
                {
                    return true;
                }
            }
        }

        // 3. Shared non-framework domain store/service dependency in controller constructors (supports in-memory stores).
        HashSet<Type> writerDeps = ResolveNonFrameworkControllerDependencies(writer.Endpoint.Transport.ControllerTypeName);
        if (writerDeps.Count > 0)
        {
            HashSet<Type> consumerDeps = ResolveNonFrameworkControllerDependencies(consumer.Endpoint.Transport.ControllerTypeName);
            foreach (Type dep in consumerDeps)
            {
                if (writerDeps.Contains(dep))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<Type> ResolveNonFrameworkControllerDependencies(string? controllerTypeName)
    {
        HashSet<Type> deps = [];
        if (string.IsNullOrWhiteSpace(controllerTypeName))
        {
            return deps;
        }

        Type? controllerType = IlBranchSeedExtractor.ResolveTypeByFullName(controllerTypeName);
        if (controllerType is null)
        {
            return deps;
        }

        foreach (ConstructorInfo ctor in controllerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                Type paramType = param.ParameterType;
                string? ns = paramType.Namespace;
                if (string.IsNullOrWhiteSpace(ns)
                    || ns.StartsWith("System", StringComparison.Ordinal)
                    || ns.StartsWith("Microsoft.", StringComparison.Ordinal)
                    || paramType.Name.EndsWith("Options", StringComparison.OrdinalIgnoreCase)
                    || paramType.Name.EndsWith("Configuration", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                deps.Add(paramType);
            }
        }

        return deps;
    }

    private static IReadOnlyCollection<string>? ExtractObservedSqlTables(IReadOnlyList<MeshHttpCallRecord>? peerCalls)
    {
        if (peerCalls is null || peerCalls.Count == 0)
        {
            return null;
        }

        HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);
        foreach (MeshHttpCallRecord call in peerCalls)
        {
            if (call.PeerSqlWriteTables is not null)
            {
                foreach (string table in call.PeerSqlWriteTables)
                {
                    if (!string.IsNullOrWhiteSpace(table))
                    {
                        tables.Add(table.Trim());
                    }
                }
            }

            if (call.PeerSqlWriteEvents is not null)
            {
                foreach (PeerSqlWriteEventRecord ev in call.PeerSqlWriteEvents)
                {
                    if (!string.IsNullOrWhiteSpace(ev.TableName))
                    {
                        tables.Add(ev.TableName.Trim());
                    }
                }
            }
        }

        return tables.Count > 0 ? tables : null;
    }

    private static string? ExtractCallerUserIdFromAuthHeader(string? authorizationHeader)
    {
        return ExtractJwtClaimValue(authorizationHeader, "sub")
            ?? ExtractJwtClaimValue(authorizationHeader, "UserIdentifier")
            ?? ExtractJwtClaimValue(authorizationHeader, "nameid")
            ?? ExtractJwtClaimValue(authorizationHeader, "user_id");
    }

    private static bool SnapshotProvesDistinctOwnerUserId(
        FlowEntityRowSnapshot snapshot,
        string ownerUserId,
        string? callerUserId)
    {
        if (!snapshot.Found || snapshot.ColumnValues.Count == 0 || string.IsNullOrWhiteSpace(ownerUserId))
        {
            return false;
        }

        foreach ((string col, string? val) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }

            if (string.Equals(col, "OwnerId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(col, "UserId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(col, "CreatorUserId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(col, "OwnerUserId", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = val.Trim();
                if (string.Equals(trimmed, ownerUserId.Trim(), StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(callerUserId)
                        || !string.Equals(trimmed, callerUserId.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed record AttackRejectionHonesty(
        bool IsExplicitAuthRejection,
        bool OwnerControlSucceeded,
        string RejectionReason,
        string InferenceSource = SecurityFlowInferenceSources.ObservedRuntime,
        bool AttackerPersonaNotOperational = false,
        bool IsTransientRejection = false,
        bool AttackSucceededOnReverify = false);

    private static async Task<AttackRejectionHonesty> VerifyAttackRejectionHonestyAsync(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        StepExecutionResult attackResult,
        string controlCacheSuffix,
        Func<CancellationToken, Task<StepExecutionResult?>> ownerControlExecutor,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<StepExecutionResult?>>? attackReverifier = null)
    {
        // W2: Transient rejections (408/429/502/503/504/timeout) MUST NEVER become a security Pass.
        if (attackResult.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(attackResult.StatusCode))
        {
            return new AttackRejectionHonesty(
                IsExplicitAuthRejection: false,
                OwnerControlSucceeded: false,
                RejectionReason: ExtractRejectionReason(attackResult),
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                IsTransientRejection: true);
        }

        // Y6: Never accept 401/403/rejection from a non-operational attacker persona as proof of authorization enforcement.
        SecurityPersonaDescriptor attackPersona = attackResult.Record.Persona;
        if (IsAttackerPersona(attackPersona))
        {
            if (!state.IsPersonaOperational(attackPersona))
            {
                return new AttackRejectionHonesty(
                    IsExplicitAuthRejection: false,
                    OwnerControlSucceeded: false,
                    RejectionReason: "AttackerPersonaNotOperational",
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                    AttackerPersonaNotOperational: true);
            }

            if (attackResult.StatusCode == StatusCodes.Status401Unauthorized && !attackResult.ReverifiedOn401)
            {
                bool stillOperational = await ReverifyPersonaOperationalMidRunAsync(
                        state,
                        attackPersona,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!stillOperational)
                {
                    return new AttackRejectionHonesty(
                        IsExplicitAuthRejection: false,
                        OwnerControlSucceeded: false,
                        RejectionReason: "AttackerPersonaNotOperational",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                        AttackerPersonaNotOperational: true);
                }
            }
        }

        // X1: ONLY HTTP 401/403 status codes (ObservedRuntime) may bypass the AuthorizedOwner control probe.
        // Any non-401/403 status (including HTTP 200 error envelopes or 400/422 matching keyword denial/not-found phrases)
        // MUST verify AuthorizedOwner succeeds before any Pass verdict can be emitted.
        bool isHttpStatusAuthRejection = attackResult.StatusCode
            is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden;
        if (isHttpStatusAuthRejection)
        {
            string httpRejectionReason = ExtractRejectionReason(attackResult);
            return new AttackRejectionHonesty(
                IsExplicitAuthRejection: true,
                OwnerControlSucceeded: false,
                RejectionReason: httpRejectionReason,
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        bool hasKeywordDenial = FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(attackResult.ResponseBody);
        bool hasNotFoundMarker = attackResult.StatusCode == StatusCodes.Status404NotFound
            || FlowDataStateOracle.ContainsEntityNotFoundMarker(attackResult.ResponseBody);
        bool hasKeywordDenialOrNotFound = hasKeywordDenial || hasNotFoundMarker;

        if (attackResult.IsSuccess && !hasKeywordDenialOrNotFound)
        {
            return new AttackRejectionHonesty(false, true, string.Empty, SecurityFlowInferenceSources.ObservedRuntime);
        }

        string rejectionReason = ExtractRejectionReason(attackResult);
        (bool isExplicitAuth, string authInferenceSource) = FlowDataStateOracle.ClassifyAuthRejection(
            attackResult.StatusCode,
            attackResult.ResponseBody);

        string cacheKey = $"{endpoint.EndpointId}|{controlCacheSuffix}";
        bool ownerOk;
        if (state.TryGetOwnerControlResult(cacheKey, out bool cachedOwnerOk))
        {
            ownerOk = cachedOwnerOk;
        }
        else
        {
            StepExecutionResult? ownerControl = await ownerControlExecutor(cancellationToken).ConfigureAwait(false);
            bool ownerControlTransient = ownerControl is not null
                && (ownerControl.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(ownerControl.StatusCode));
            ownerOk = ownerControl is { IsSuccess: true } && !ownerControlTransient;
            if (ownerControl is not null && !ownerControlTransient)
            {
                state.RecordOwnerControlResult(cacheKey, ownerOk);
            }
        }

        if (!ownerOk)
        {
            return new AttackRejectionHonesty(
                IsExplicitAuthRejection: false,
                OwnerControlSucceeded: false,
                RejectionReason: rejectionReason,
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        // W2 Requirement 3: When owner control succeeded but the original rejection did not cite auth/ownership
        // or not-found (neither HTTP 401/403/404 nor explicit denial/not-found markers), immediately re-send
        // the attack right after owner control to verify the denial is stable and not a transient/flaky block.
        if (!isExplicitAuth && !hasNotFoundMarker && attackReverifier is not null)
        {
            StepExecutionResult? reverifyStep = await attackReverifier(cancellationToken).ConfigureAwait(false);
            if (reverifyStep is not null)
            {
                if (reverifyStep.IsTransientRejection || FlowDataStateOracle.IsTransientRejectionStatus(reverifyStep.StatusCode))
                {
                    return new AttackRejectionHonesty(
                        IsExplicitAuthRejection: false,
                        OwnerControlSucceeded: false,
                        RejectionReason: ExtractRejectionReason(reverifyStep),
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                        IsTransientRejection: true);
                }

                bool reverifyHasDenialOrNotFound =
                    FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(reverifyStep.ResponseBody)
                    || FlowDataStateOracle.ContainsEntityNotFoundMarker(reverifyStep.ResponseBody);
                if (reverifyStep.IsSuccess && !reverifyHasDenialOrNotFound)
                {
                    return new AttackRejectionHonesty(
                        IsExplicitAuthRejection: false,
                        OwnerControlSucceeded: false,
                        RejectionReason: $"AttackSucceededOnReverify(HTTP {reverifyStep.StatusCode})",
                        InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                        AttackSucceededOnReverify: true);
                }
            }
        }

        return new AttackRejectionHonesty(
            IsExplicitAuthRejection: isExplicitAuth,
            OwnerControlSucceeded: true,
            RejectionReason: rejectionReason,
            InferenceSource: isExplicitAuth ? authInferenceSource : SecurityFlowInferenceSources.ObservedRuntime);
    }

    private static string ExtractRejectionReason(StepExecutionResult step)
    {
        if (!string.IsNullOrWhiteSpace(step.ResponseBody))
        {
            string trimmed = step.ResponseBody.TrimStart();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        string? code = null;
                        string? msg = null;
                        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                        {
                            if (code is null && (string.Equals(prop.Name, "errorCode", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "code", StringComparison.OrdinalIgnoreCase))
                                && prop.Value.ValueKind == JsonValueKind.String)
                            {
                                code = prop.Value.GetString();
                            }
                            else if (msg is null && (string.Equals(prop.Name, "message", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "detail", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase))
                                && prop.Value.ValueKind == JsonValueKind.String)
                            {
                                msg = prop.Value.GetString();
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(msg))
                        {
                            return Truncate($"{code}: {msg}", 160);
                        }

                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            return Truncate(msg, 160);
                        }

                        if (!string.IsNullOrWhiteSpace(code))
                        {
                            return Truncate(code, 160);
                        }
                    }
                }
                catch (JsonException ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Failed parsing rejection response JSON for reason extraction: {Message}",
                        ex.Message);
                }
            }
        }

        return $"HTTP {step.StatusCode}";
    }

    private static bool ValuesRepresentSameScalar(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (decimal.TryParse(a, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal decA)
            && decimal.TryParse(b, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal decB))
        {
            return decA == decB;
        }

        return false;
    }

    private static bool ResponseContainsMutatedDomainPayload(string? responseBody, IReadOnlyList<string> mutatedFields)
    {
        if (!ResponseContainsNonEmptyDomainPayload(responseBody))
        {
            return false;
        }

        if (mutatedFields.Count == 0 || string.IsNullOrWhiteSpace(responseBody))
        {
            return true;
        }

        foreach (string field in mutatedFields)
        {
            if (responseBody.Contains(field, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return true;
    }

    private static bool ResponseContainsNonEmptyDomainPayload(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(responseBody, out _))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return trimmed.Length > 0;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return false;
            }

            JsonElement payload = unwrapped.Value;
            return payload.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => false,
                JsonValueKind.Array => payload.GetArrayLength() > 0,
                JsonValueKind.Object => payload.EnumerateObject().Any(),
                JsonValueKind.String => !string.IsNullOrWhiteSpace(payload.GetString()),
                _ => true
            };
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Could not parse response JSON while checking non-empty domain payload: {Message}",
                ex.Message);
            return false;
        }
    }

    private static List<string> GetDtoPropertyNames(MApiSecurityEndpointNode endpoint)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(field.FieldPath);
            if (seen.Add(leaf))
            {
                names.Add(leaf);
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.CanWrite && prop.GetIndexParameters().Length == 0 && seen.Add(prop.Name))
                    {
                        names.Add(prop.Name);
                    }
                }
            }
        }

        return names;
    }

    private static List<string> GetWritableNonIdStringFieldNames(MApiSecurityEndpointNode endpoint)
    {
        List<string> fields = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (IsStringType(field.TypeName) && !field.IsEmail && string.IsNullOrWhiteSpace(field.RegexPattern))
            {
                string leaf = ExtractLeafName(field.FieldPath);
                if (!string.Equals(leaf, "id", StringComparison.OrdinalIgnoreCase)
                    && !leaf.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                    && !OwnershipFieldNames.Contains(leaf)
                    && !PrivilegeFieldNames.Contains(leaf)
                    && seen.Add(leaf))
                {
                    fields.Add(leaf);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (unwrapped == typeof(string)
                        && !string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase)
                        && !prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        && !OwnershipFieldNames.Contains(prop.Name)
                        && !PrivilegeFieldNames.Contains(prop.Name)
                        && seen.Add(prop.Name))
                    {
                        fields.Add(prop.Name);
                    }
                }
            }
        }

        return fields;
    }

    private static bool HasBodyIdProperty(MApiSecurityEndpointNode endpoint, string singularResourceName)
    {
        string singularId = $"{singularResourceName}Id";
        return GetDtoPropertyNames(endpoint).Any(p =>
            string.Equals(p, "id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, singularId, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonObject? TryExtractUnwrappedObjectCopy(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (unwrapped.HasValue && unwrapped.Value.ValueKind == JsonValueKind.Object)
            {
                return JsonNode.Parse(unwrapped.Value.GetRawText())?.AsObject();
            }
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Could not unwrap read-back JSON object: {Message}",
                ex.Message);
        }

        return null;
    }

    private static Dictionary<string, string> ExtractMatchableRequestFields(string? requestBody)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(requestBody))
        {
            return result;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string? val = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val) && val.Length >= 3)
                    {
                        result[prop.Name] = val;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Failed parsing producer request body for R1 fallback field matching: {Message}",
                ex.Message);
        }

        return result;
    }

    private static string? FindCreatedIdInCollectionResponse(
        string responseBody,
        string singularResourceName,
        Dictionary<string, string> sentMatchFields,
        HashSet<string> knownIds,
        ILogger logger)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return null;
            }

            JsonElement collection = unwrapped.Value;
            if (collection.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "items", "records", "list", "results", "rows", "data" })
                {
                    foreach (JsonProperty prop in collection.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase)
                            && prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            collection = prop.Value;
                            break;
                        }
                    }

                    if (collection.ValueKind == JsonValueKind.Array)
                    {
                        break;
                    }
                }
            }

            if (collection.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? bestFieldMatchedId = null;
            string? newestUnknownId = null;

            foreach (JsonElement item in collection.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? itemId = ResponseEnvelopeInspector.ExtractIdFromJsonElement(item, singularResourceName);
                if (string.IsNullOrWhiteSpace(itemId))
                {
                    continue;
                }

                bool isNew = !knownIds.Contains(itemId);
                if (isNew)
                {
                    newestUnknownId = itemId;
                }

                if (sentMatchFields.Count > 0 && isNew && ItemMatchesSentFields(item, sentMatchFields))
                {
                    bestFieldMatchedId = itemId;
                }
            }

            // W2: NEVER fall back to arbitrary pre-existing lastId!
            return bestFieldMatchedId ?? newestUnknownId;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Failed parsing collection Reader response during R1 fallback: {Message}",
                ex.Message);
            return null;
        }
    }

    private static bool ItemMatchesSentFields(JsonElement item, Dictionary<string, string> sentMatchFields)
    {
        foreach (JsonProperty prop in item.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (sentMatchFields.TryGetValue(prop.Name, out string? expectedVal)
                && string.Equals(prop.Value.GetString()?.Trim(), expectedVal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SnapshotMatchesSentFields(FlowEntityRowSnapshot snap, Dictionary<string, string> sentMatchFields)
    {
        if (!snap.Found || snap.ColumnValues.Count == 0 || sentMatchFields.Count == 0)
        {
            return false;
        }

        foreach ((string colName, string? colVal) in snap.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal))
            {
                continue;
            }

            if (sentMatchFields.TryGetValue(colName, out string? expectedVal)
                && string.Equals(colVal.Trim(), expectedVal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SnapshotMatchesCreator(
        FlowEntityRowSnapshot snap,
        string? creatorUserId,
        string? creatorTenantId)
    {
        if (!snap.Found)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(creatorTenantId))
        {
            foreach ((string col, string? val) in snap.ColumnValues)
            {
                if (string.Equals(col, "TenantId", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(val)
                    && !string.Equals(val.Trim(), creatorTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(creatorUserId))
        {
            foreach ((string col, string? val) in snap.ColumnValues)
            {
                if ((string.Equals(col, "OwnerId", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(col, "OwnerUserId", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(col, "CreatorUserId", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(col, "UserId", StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrWhiteSpace(val)
                    && !string.Equals(val.Trim(), creatorUserId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SnapshotMatchesFamily(FlowEntityRowSnapshot snap, ResourceFamilyGroup family)
    {
        if (!snap.Found)
        {
            return false;
        }

        string normalizedFamily = family.ResourceFamily.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        string singular = family.SingularName.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        string table = (snap.TableName ?? string.Empty).Replace("_", string.Empty, StringComparison.Ordinal);
        string clr = (snap.EntityTypeName ?? string.Empty).Replace("_", string.Empty, StringComparison.Ordinal);

        return table.Contains(singular, StringComparison.OrdinalIgnoreCase)
            || clr.Contains(singular, StringComparison.OrdinalIgnoreCase)
            || table.Contains(normalizedFamily, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// W2: Lightweight <c>SELECT [pkCol] FROM [table]</c> snapshot of existing primary keys for the matching
    /// resource-family table across local and peer relational <see cref="DbContext"/>s.
    /// Honors explicit <paramref name="explicitTableMappings"/> and NEVER scans unrelated tables or runs <c>SELECT *</c>.
    /// Returns <see langword="null"/> when no matching relational table exists (e.g., in-memory non-EF hosts).
    /// </summary>
    private static async Task<HashSet<string>?> CaptureTablePrimaryKeysAsync(
        IServiceProvider hostServices,
        ResourceFamilyGroup family,
        IReadOnlyDictionary<string, string>? explicitTableMappings,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? observedTables = null)
    {
        List<IServiceProvider> providers = [hostServices];
        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
            {
                if (!ReferenceEquals(peerProvider, hostServices))
                {
                    providers.Add(peerProvider);
                }
            }
        }

        string normalizedFamily = NormalizeResourceKey(family.ResourceFamily);
        string normalizedSingular = NormalizeResourceKey(family.SingularName);
        string? explicitMappedTable = ResolveExplicitMappedTableName(family, explicitTableMappings);
        string? normalizedExplicitTable = !string.IsNullOrWhiteSpace(explicitMappedTable)
            ? NormalizeResourceKey(explicitMappedTable)
            : null;
        HashSet<string> normalizedObservedTables = new(StringComparer.OrdinalIgnoreCase);
        if (observedTables is { Count: > 0 })
        {
            foreach (string rawTable in observedTables)
            {
                if (!string.IsNullOrWhiteSpace(rawTable)
                    && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(rawTable))
                {
                    normalizedObservedTables.Add(NormalizeResourceKey(rawTable));
                }
            }
        }

        bool observedAnyMatchingTable = false;
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

        foreach (IServiceProvider provider in providers)
        {
            IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
            {
                continue;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            foreach (Type dbCtxType in DiscoverLoadedDbContextTypes(logger))
            {
                DbContext? dbContext;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbCtxType) as DbContext;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[CombinatorialFlowMatrixRunner] Could not resolve DbContext '{DbContextType}' while snapshotting table primary keys: {Message}",
                        dbCtxType.FullName,
                        ex.Message);
                    continue;
                }

                if (dbContext is null || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    string? tableName = entityType.GetTableName();
                    if (string.IsNullOrWhiteSpace(tableName))
                    {
                        continue;
                    }

                    string normalizedTable = NormalizeResourceKey(tableName);
                    string normalizedClr = NormalizeResourceKey(entityType.ClrType.Name);

                    bool matchesTable;
                    if (!string.IsNullOrWhiteSpace(normalizedExplicitTable))
                    {
                        matchesTable = string.Equals(normalizedTable, normalizedExplicitTable, StringComparison.OrdinalIgnoreCase);
                    }
                    else if (normalizedObservedTables.Count > 0)
                    {
                        matchesTable = normalizedObservedTables.Contains(normalizedTable);
                    }
                    else
                    {
                        matchesTable = string.Equals(normalizedTable, normalizedFamily, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedTable, normalizedSingular, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedClr, normalizedFamily, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(normalizedClr, normalizedSingular, StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrWhiteSpace(normalizedSingular)
                                && (normalizedTable.Contains(normalizedSingular, StringComparison.OrdinalIgnoreCase)
                                    || normalizedClr.Contains(normalizedSingular, StringComparison.OrdinalIgnoreCase)));
                    }

                    if (!matchesTable)
                    {
                        continue;
                    }

                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count != 1)
                    {
                        continue;
                    }

                    string? pkCol = pk.Properties[0].GetColumnName(StoreObjectIdentifier.Table(tableName, entityType.GetSchema()))
                        ?? pk.Properties[0].GetColumnName();
                    if (string.IsNullOrWhiteSpace(pkCol))
                    {
                        continue;
                    }

                    bool readOk = await ReadPrimaryKeysFromTableAsync(
                            dbContext,
                            tableName,
                            entityType.GetSchema(),
                            pkCol,
                            keys,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (readOk)
                    {
                        observedAnyMatchingTable = true;
                    }
                }
            }
        }

        return observedAnyMatchingTable ? keys : null;
    }

    private static async Task<bool> ReadPrimaryKeysFromTableAsync(
        DbContext dbContext,
        string tableName,
        string? schema,
        string pkColumn,
        HashSet<string> destinationKeys,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            DbConnection connection = dbContext.Database.GetDbConnection();
            bool openedHere = false;
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                openedHere = true;
            }

            try
            {
                string providerName = dbContext.Database.ProviderName ?? string.Empty;
                string quotedTable = FormatQuotedTableName(providerName, schema, tableName);
                string quotedPk = QuoteSqlIdentifier(providerName, pkColumn);

                await using DbCommand cmd = connection.CreateCommand();
                cmd.CommandText = $"SELECT {quotedPk} FROM {quotedTable}";
                cmd.CommandType = CommandType.Text;

                await using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0))
                    {
                        continue;
                    }

                    object rawVal = reader.GetValue(0);
                    string? keyStr = rawVal is Guid guid
                        ? guid.ToString("D")
                        : Convert.ToString(rawVal, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(keyStr))
                    {
                        destinationKeys.Add(keyStr.Trim());
                    }
                }

                return true;
            }
            finally
            {
                if (openedHere && connection.State == ConnectionState.Open)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] Failed snapshotting primary keys for table '{TableName}': {Message}",
                tableName,
                ex.Message);
            return false;
        }
    }

    private static string? ResolveExplicitMappedTableName(
        ResourceFamilyGroup family,
        IReadOnlyDictionary<string, string>? explicitTableMappings)
    {
        if (explicitTableMappings is null || explicitTableMappings.Count == 0)
        {
            return null;
        }

        if (explicitTableMappings.TryGetValue(family.ResourceFamily, out string? direct) && !string.IsNullOrWhiteSpace(direct))
        {
            return direct.Trim();
        }

        if (explicitTableMappings.TryGetValue(family.SingularName, out string? singularDirect) && !string.IsNullOrWhiteSpace(singularDirect))
        {
            return singularDirect.Trim();
        }

        string normalizedFamily = NormalizeResourceKey(family.ResourceFamily);
        string normalizedSingular = NormalizeResourceKey(family.SingularName);
        foreach ((string key, string value) in explicitTableMappings)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            string normalizedKey = NormalizeResourceKey(key);
            if (string.Equals(normalizedKey, normalizedFamily, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedKey, normalizedSingular, StringComparison.OrdinalIgnoreCase))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static string NormalizeResourceKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value
            .Trim()
            .Trim('"', '`', '[', ']')
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
    }

    private static string FormatQuotedTableName(string providerName, string? schema, string tableName)
    {
        bool isSqlite = providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        if (isSqlite || string.IsNullOrWhiteSpace(schema))
        {
            return QuoteSqlIdentifier(providerName, tableName);
        }

        return $"{QuoteSqlIdentifier(providerName, schema)}.{QuoteSqlIdentifier(providerName, tableName)}";
    }

    private static string QuoteSqlIdentifier(string providerName, string identifier)
    {
        if (providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Postgres", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        if (providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("Pomelo", StringComparison.OrdinalIgnoreCase)
            || providerName.Contains("MariaDb", StringComparison.OrdinalIgnoreCase))
        {
            return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
        }

        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
    }

    private static IReadOnlyList<Type> DiscoverLoadedDbContextTypes(ILogger logger)
    {
        List<Type> found = [];
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            string? name = assembly.GetName().Name;
            if (string.IsNullOrWhiteSpace(name)
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                foreach (Type type in assembly.GetTypes())
                {
                    if (type.IsClass && !type.IsAbstract && !type.IsGenericTypeDefinition && typeof(DbContext).IsAssignableFrom(type))
                    {
                        found.Add(type);
                    }
                }
            }
            catch (ReflectionTypeLoadException rtle)
            {
                foreach (Type? type in rtle.Types)
                {
                    if (type is not null && type.IsClass && !type.IsAbstract && !type.IsGenericTypeDefinition && typeof(DbContext).IsAssignableFrom(type))
                    {
                        found.Add(type);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Failed enumerating DbContext types in assembly '{Assembly}': {Message}",
                    name,
                    ex.Message);
            }
        }

        return found;
    }

    private IReadOnlyList<string> ResolveMatchingFamilyKeys(ResourceFlowGraph flowGraph, string seedKey)
    {
        HashSet<string> matched = new(StringComparer.OrdinalIgnoreCase);
        (IReadOnlyList<string> prefixSegments, _) = ResourceFlowGraphBuilder.ParseRoutePrefixBeforeFirstParam(seedKey);
        string? twoSegmentKey = prefixSegments.Count >= 2 ? $"{prefixSegments[0]}/{prefixSegments[1]}" : null;
        string extracted = _graphBuilder.ExtractResourceFamily(seedKey);
        string primaryKey = !string.IsNullOrWhiteSpace(twoSegmentKey) && flowGraph.Families.ContainsKey(twoSegmentKey)
            ? twoSegmentKey
            : extracted;
        string primarySingular = ResourceFlowGraphBuilder.SingularizeResourceName(primaryKey);
        string leafSingular = !string.IsNullOrWhiteSpace(twoSegmentKey)
            ? ResourceFlowGraphBuilder.SingularizeResourceName(twoSegmentKey)
            : primarySingular;
        matched.Add(primaryKey);

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values)
        {
            if (string.Equals(family.ResourceFamily, primaryKey, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(twoSegmentKey)
                    && string.Equals(family.ResourceFamily, twoSegmentKey, StringComparison.OrdinalIgnoreCase))
                || string.Equals(family.SingularName, primarySingular, StringComparison.OrdinalIgnoreCase)
                || string.Equals(family.SingularName, leafSingular, StringComparison.OrdinalIgnoreCase)
                || string.Equals(family.SingularName, extracted, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(family.ResourceFamily);
            }
        }

        return matched.ToList();
    }

    private static bool IsGenuineApplicationCrash5xx(
        StepExecutionResult step,
        string? diagnostics,
        IConfiguration? configuration)
    {
        return step.StatusCode >= 500
            && !RuntimeFailureClassifier.IsDownstreamUnavailable(step.StatusCode, step.ResponseBody, diagnostics)
            && !RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(diagnostics, step.ResponseBody)
            && !RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(step.ResponseBody, diagnostics, out _)
            && !RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                step.HitVirtualGrpc,
                step.StatusCode,
                step.ResponseBody,
                diagnostics,
                step.VirtualGrpcCalls)
            && !RuntimeFailureClassifier.TryDetectServiceRegistrationGap(step.ResponseBody, diagnostics, configuration, out _, out _);
    }

    private static bool TryClassifyNonSecurityWalkFailure(
        SimulationExecutionState state,
        ClassifiedEndpointNode current,
        StepExecutionResult stepResult,
        bool leaksStackTrace)
    {
        if (leaksStackTrace)
        {
            return false;
        }

        string? stepDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, stepResult.ProbeId);
        string probeMeta = string.IsNullOrWhiteSpace(stepResult.ProbeId) ? string.Empty : $"ProbeId={stepResult.ProbeId}; ";
        string exceptionMeta = string.IsNullOrWhiteSpace(stepDiagnostics) ? string.Empty : $"; {stepDiagnostics}";

        if (RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(stepDiagnostics, stepResult.ResponseBody))
        {
            state.AddFindingIfUnique(
                dedupKey: $"TierA|DownstreamMethodUnimplemented|{current.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Medium,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = current.Endpoint.EndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = $"{current.Endpoint.EndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP {stepResult.StatusCode} instead of 501/503.",
                    Evidence = $"{probeMeta}Cause=DownstreamMethodUnimplemented; Status=HTTP {stepResult.StatusCode}; Seed=0x{state.Seed:X16}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            return true;
        }

        if (RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
            stepResult.HitVirtualGrpc,
            stepResult.StatusCode,
            stepResult.ResponseBody,
            stepDiagnostics,
            stepResult.VirtualGrpcCalls))
        {
            state.AddFindingIfUnique(
                dedupKey: $"TierA|VirtualDownstreamContractArtifact|{current.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Info,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = current.Endpoint.EndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = $"{current.Endpoint.EndpointId}: virtual gRPC downstream stub reply triggered a contract-parsing exception (HTTP {stepResult.StatusCode}) during adaptive walk; artifact of synthetic downstream payload rather than a confirmed unhandled application defect.",
                    Evidence = $"{probeMeta}Cause=VirtualDownstreamContractArtifact; Status=HTTP {stepResult.StatusCode}; Seed=0x{state.Seed:X16}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            return true;
        }

        if (RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(stepResult.ResponseBody, stepDiagnostics, out string? missingObject))
        {
            string missingLabel = string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject;
            state.AddFindingIfUnique(
                dedupKey: $"TierA|SchemaGap|{current.Endpoint.EndpointId}|{missingLabel}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Info,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = current.Endpoint.EndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = $"{current.Endpoint.EndpointId}: database schema provisioning gap — missing object '{missingLabel}' caused HTTP {stepResult.StatusCode} (environment/migration gap, not an input-validation or security defect).",
                    Evidence = $"{probeMeta}Cause=SchemaProvisioningGap; MissingObject={missingLabel}; Status=HTTP {stepResult.StatusCode}; Seed=0x{state.Seed:X16}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            return true;
        }

        if (RuntimeFailureClassifier.IsDownstreamUnavailable(stepResult.StatusCode, stepResult.ResponseBody, stepDiagnostics))
        {
            state.AddFindingIfUnique(
                dedupKey: $"TierA|DownstreamUnavailable|{current.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Info,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = current.Endpoint.EndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = $"{current.Endpoint.EndpointId}: graceful downstream dependency unavailability (HTTP {stepResult.StatusCode}) observed during adaptive walk; not an unhandled application 500.",
                    Evidence = $"{probeMeta}Cause=DownstreamUnavailable; Status=HTTP {stepResult.StatusCode}; Response={Truncate(stepResult.ResponseBody, 180)}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            return true;
        }

        IConfiguration? walkConfiguration = state.Context.HostContext.Services.GetService<IConfiguration>();
        if (RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
            stepResult.ResponseBody,
            stepDiagnostics,
            walkConfiguration,
            out string? missingService,
            out string? disabledConfigFlags))
        {
            string missingServiceLabel = string.IsNullOrWhiteSpace(missingService) ? "unknown" : missingService;
            string flagsSegment = string.IsNullOrWhiteSpace(disabledConfigFlags)
                ? string.Empty
                : $"; DisabledConfigFlags={disabledConfigFlags}";
            string flagsClause = string.IsNullOrWhiteSpace(disabledConfigFlags)
                ? string.Empty
                : $" (disabled config flags: {disabledConfigFlags})";
            state.AddFindingIfUnique(
                dedupKey: $"TierA|ServiceRegistrationGap|{current.Endpoint.EndpointId}|{missingServiceLabel}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Low,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = current.Endpoint.EndpointId,
                    LocationType = nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = "TierA_AdaptiveRandomWalk",
                    Message = $"{current.Endpoint.EndpointId}: DI/module service registration gap — missing service '{missingServiceLabel}'{flagsClause} caused HTTP {stepResult.StatusCode} during adaptive walk (configuration/module-mode defect, not an input-validation crash).",
                    Evidence = $"{probeMeta}Cause=ServiceRegistrationGap; MissingService={missingServiceLabel}{flagsSegment}; Status=HTTP {stepResult.StatusCode}; Seed=0x{state.Seed:X16}{exceptionMeta}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            return true;
        }

        return false;
    }

    private Task<IReadOnlyList<SecurityFlowStepRecord>> ShrinkCausalTranscriptAsync(
        IReadOnlyList<SecurityFlowStepRecord> steps,
        IReadOnlyList<string> requiredLabels,
        CancellationToken cancellationToken)
    {
        HashSet<string> requiredSet = new(requiredLabels.Where(static l => !string.IsNullOrWhiteSpace(l)), StringComparer.OrdinalIgnoreCase);

        return _shrinker.ShrinkAsync(
            steps,
            (candidate, _) =>
            {
                HashSet<string> present = new(StringComparer.OrdinalIgnoreCase);
                foreach (SecurityFlowStepRecord step in candidate)
                {
                    if (!string.IsNullOrWhiteSpace(step.ChainLabel))
                    {
                        present.Add(step.ChainLabel);
                    }
                }

                return Task.FromResult(requiredSet.IsSubsetOf(present));
            },
            cancellationToken);
    }

    private static string? FindMatchingParsedEnumValue(string propertyName, EndpointBranchSeedCorpus? corpus)
    {
        if (corpus is null || corpus.ParsedEnumTypes.Count == 0)
        {
            return null;
        }

        foreach ((string enumTypeName, IReadOnlyList<string> enumValues) in corpus.ParsedEnumTypes)
        {
            if (enumValues.Count == 0)
            {
                continue;
            }

            if (enumTypeName.Contains(propertyName, StringComparison.OrdinalIgnoreCase)
                || propertyName.Contains(enumTypeName, StringComparison.OrdinalIgnoreCase))
            {
                return enumValues[^1];
            }
        }

        return null;
    }

    private string? BuildTransitionOrEmptyBodyJson(MApiSecurityEndpointNode endpoint)
    {
        if (!RequiresRequestBody(endpoint))
        {
            return null;
        }

        JsonObject? baseline = _boundaryExtractor.BuildBaselinePayload(endpoint);
        return baseline is not null ? baseline.ToJsonString() : "{}";
    }

    private static JsonNode ConvertIdForField(
        MApiSecurityEndpointNode endpoint,
        string fieldPath,
        string rawId)
    {
        MFieldConstraintDescriptor? matchedField = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(f => string.Equals(f.FieldPath, fieldPath, StringComparison.OrdinalIgnoreCase));

        if (matchedField is not null && IsIntegralNumericType(matchedField.TypeName))
        {
            if (long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long numericId))
            {
                return JsonValue.Create(numericId);
            }
        }

        return JsonValue.Create(rawId);
    }

    private static JsonNode ConvertValueForClrType(string rawValue, Type targetType)
    {
        if ((targetType == typeof(long) || targetType == typeof(int))
            && long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
        {
            return JsonValue.Create(num);
        }

        return JsonValue.Create(rawValue);
    }

    private static string? ExtractResourceId(
        ResourceValuePool pool,
        string resourceFamily,
        SecurityPersonaDescriptor persona,
        StepExecutionResult result,
        string? preferredProperty = null,
        bool isCreatedOrSeeded = false)
    {
        if (ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(result.ResponseBody, out _))
        {
            return null;
        }

        string? extracted = pool.ExtractAndRecordFromJson(
            resourceFamily,
            persona,
            result.ResponseBody,
            preferredProperty,
            isCreatedOrSeeded);

        if (!string.IsNullOrWhiteSpace(extracted))
        {
            return extracted;
        }

        if (!string.IsNullOrWhiteSpace(result.LocationHeader))
        {
            string trimmedPath = result.LocationHeader.Split('?', '#')[0].TrimEnd('/');
            int slashIndex = trimmedPath.LastIndexOf('/');
            if (slashIndex >= 0 && slashIndex + 1 < trimmedPath.Length)
            {
                string segmentId = trimmedPath[(slashIndex + 1)..];
                if (!string.IsNullOrWhiteSpace(segmentId))
                {
                    pool.RecordValue(resourceFamily, persona, preferredProperty ?? "id", segmentId, isCreatedOrSeeded);
                    return segmentId;
                }
            }
        }

        return null;
    }

    private static string? EvaluateSecondOrderTrigger(
        SecondOrderCanaryEntry canary,
        string responseBody,
        ISecurityTestHostContext hostContext,
        int outboundCountBefore,
        IReadOnlyList<ISecondOrderTaintSinkMonitor> monitors,
        int[] monitorSnapshots,
        ScopedEfSqlTaintListener? ossSqlListener)
    {
        if (string.Equals(canary.Kind, "Ssti", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(responseBody)
                && responseBody.Contains(TemplateEvaluatedMarker, StringComparison.Ordinal))
            {
                return $"TemplateEvaluationDetected(ExpectedUnevaluated='{TemplateCanaryToken}', ObservedEvaluated='{TemplateEvaluatedMarker}')";
            }

            return null;
        }

        if (string.Equals(canary.Kind, "PdfSsrf", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<Uri> outboundUris = GetOutboundUris(hostContext);
            for (int i = outboundCountBefore; i < outboundUris.Count; i++)
            {
                string uriText = outboundUris[i].ToString();
                if (uriText.Contains(OutboundCanaryHost, StringComparison.OrdinalIgnoreCase)
                    || uriText.Contains(OutboundCanaryPathToken, StringComparison.OrdinalIgnoreCase))
                {
                    return $"SecondOrderOutboundHttpDetected(Uri='{uriText}')";
                }
            }

            return null;
        }

        for (int i = 0; i < monitors.Count && i < monitorSnapshots.Length; i++)
        {
            string? evidence = monitors[i].FindTriggeredEvidenceSince(monitorSnapshots[i], canary.CanaryToken);
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                return evidence;
            }
        }

        if (ossSqlListener is not null && !string.IsNullOrWhiteSpace(ossSqlListener.MatchedCommandText))
        {
            string excerpt = Truncate(ossSqlListener.MatchedCommandText, 200);
            return $"SecondOrderSqlTaintDetected(Canary='{canary.CanaryToken}', CommandText='{excerpt}')";
        }

        return null;
    }

    private static int GetOutboundUriSnapshotCount(ISecurityTestHostContext hostContext)
        => GetOutboundUris(hostContext).Count;

    private static IReadOnlyList<Uri> GetOutboundUris(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(SandboxPropertyKeys.OutboundHttpUris, out object? raw))
        {
            if (raw is IReadOnlyList<Uri> uriList)
            {
                return uriList;
            }

            if (raw is IEnumerable<Uri> uriSeq)
            {
                return uriSeq.ToList();
            }
        }

        return [];
    }

    private static bool HasRoutePlaceholder(MApiSecurityEndpointNode endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            return false;
        }

        foreach (Match match in RoutePlaceholderRegex.Matches(endpoint.Transport.RouteTemplate))
        {
            string name = match.Groups[2].Value;
            if (!string.Equals(name, "version", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractFirstRouteParamName(MApiSecurityEndpointNode endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            return null;
        }

        foreach (Match match in RoutePlaceholderRegex.Matches(endpoint.Transport.RouteTemplate))
        {
            string name = match.Groups[2].Value;
            if (!string.Equals(name, "version", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    private static bool RequiresRequestBody(MApiSecurityEndpointNode endpoint)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        return verb is "POST" or "PUT" or "PATCH";
    }

    private static string MaterializeRoute(
        MApiSecurityEndpointNode endpoint,
        string? resourceId,
        (string Name, string Value)? namedOverride = null,
        SimulationExecutionState? state = null)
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

            if (namedOverride.HasValue
                && string.Equals(paramName, namedOverride.Value.Name, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.EscapeDataString(namedOverride.Value.Value);
            }

            routeParamTypes.TryGetValue(paramName, out string? paramType);
            bool requiresGuid = constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(resourceId)
                && (!requiresGuid || Guid.TryParse(resourceId, out _)))
            {
                return Uri.EscapeDataString(resourceId);
            }

            if (requiresGuid)
            {
                return state is not null
                    ? state.NextDeterministicGuid().ToString("D")
                    : "11111111-1111-4111-8111-111111111111";
            }

            if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
            {
                return "true";
            }

            return "1";
        });
    }

    private static void SetCamelCaseProperty(JsonObject root, string fieldPath, JsonNode? value)
    {
        string[] parts = fieldPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return;
        }

        JsonObject current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string segment = ToCamelCase(parts[i]);
            if (current[segment] is not JsonObject child)
            {
                child = new JsonObject();
                current[segment] = child;
            }

            current = child;
        }

        string leaf = ToCamelCase(parts[^1]);
        current[leaf] = value;
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string SanitizeTag(string name)
    {
        StringBuilder sb = new(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.Length > 0 ? sb.ToString() : "field";
    }

    private static string ExtractLeafName(string fieldPath)
    {
        int dotIndex = fieldPath.LastIndexOf('.');
        return dotIndex >= 0 && dotIndex + 1 < fieldPath.Length
            ? fieldPath[(dotIndex + 1)..]
            : fieldPath;
    }

    private static bool IsStringType(string? typeName)
    {
        return !string.IsNullOrWhiteSpace(typeName)
            && (typeName.Equals("System.String", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("string", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsIntegralNumericType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return typeName.Contains("Int16", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int32", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("int", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("long", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumericType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return IsIntegralNumericType(typeName)
            || typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Single", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumericClrType(Type type)
    {
        return type == typeof(int)
            || type == typeof(long)
            || type == typeof(short)
            || type == typeof(decimal)
            || type == typeof(double)
            || type == typeof(float);
    }

    private static string FormatStepChainEvidence(IReadOnlyList<SecurityFlowStepRecord> steps)
    {
        return string.Join(
            " -> ",
            steps.Select(static s =>
                $"Step{s.StepIndex + 1}[{s.ChainLabel ?? s.Method}:{s.Persona}] {s.Method} {s.RequestUri} => HTTP {s.StatusCode}"));
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxChars ? value : value[..maxChars] + "...";
    }

    private async Task<bool> ReplayWalkForFailureAsync(
        SimulationExecutionState state,
        IReadOnlyList<SecurityFlowStepRecord> candidateSteps,
        Dictionary<int, MApiSecurityEndpointNode> endpointByStepIndex,
        int targetFailingStepIndex,
        bool isDevelopment,
        CancellationToken cancellationToken)
    {
        if (candidateSteps.Count == 0 || candidateSteps[^1].StepIndex != targetFailingStepIndex)
        {
            return false;
        }

        for (int i = 0; i < candidateSteps.Count; i++)
        {
            SecurityFlowStepRecord step = candidateSteps[i];
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(1))
            {
                return false;
            }

            if (!endpointByStepIndex.TryGetValue(step.StepIndex, out MApiSecurityEndpointNode? ep))
            {
                return false;
            }

            StepExecutionResult replay = await SendStepAsync(
                    state,
                    ep,
                    step.RequestUri,
                    step.Persona,
                    step.RequestBody,
                    step.StepIndex,
                    chainLabel: "ShrinkReplay",
                    cancellationToken)
                .ConfigureAwait(false);

            if (i == candidateSteps.Count - 1)
            {
                string? replayDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, replay.ProbeId);
                IConfiguration? replayConfiguration = state.Context.HostContext.Services.GetService<IConfiguration>();
                bool is5xx = IsGenuineApplicationCrash5xx(replay, replayDiagnostics, replayConfiguration);
                bool leaks = !isDevelopment
                    && !string.IsNullOrWhiteSpace(replay.ResponseBody)
                    && (replay.ResponseBody.Contains("   at ", StringComparison.Ordinal)
                        || replay.ResponseBody.Contains("StackTrace", StringComparison.Ordinal));

                return (is5xx && !replay.TriggeredOutboundBlock) || leaks;
            }
        }

        return false;
    }

    private static ClassifiedEndpointNode PickNextCausalNode(
        ResourceFlowGraph flowGraph,
        List<ClassifiedEndpointNode> allNodes,
        ClassifiedEndpointNode current,
        ref ulong prng)
    {
        if ((NextRandom(ref prng) % 4UL) != 0UL)
        {
            List<ClassifiedEndpointNode> causalNeighbors = [];

            if (flowGraph.Families.TryGetValue(current.ResourceFamily, out ResourceFamilyGroup? family))
            {
                causalNeighbors.AddRange(family.Endpoints.Where(n => !ReferenceEquals(n, current)));
            }

            foreach (InferredResourceLink link in flowGraph.CrossResourceLinks)
            {
                if (ReferenceEquals(link.Producer, current))
                {
                    causalNeighbors.Add(link.Consumer);
                }
            }

            if (causalNeighbors.Count > 0)
            {
                return causalNeighbors[(int)(NextRandom(ref prng) % (ulong)causalNeighbors.Count)];
            }
        }

        return allNodes[(int)(NextRandom(ref prng) % (ulong)allNodes.Count)];
    }

    private static SecurityPersonaDescriptor PickWalkPersona(
        ref ulong prng,
        ClassifiedEndpointNode node,
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas)
    {
        if (node.Endpoint.EndpointAuth.HasAllowAnonymous
            || node.Endpoint.EndpointAuth.HasPublicEndpointAttribute
            || unauthorizedPersonas.Count == 0)
        {
            return SecurityPersonaDescriptor.AuthorizedOwner;
        }

        ulong pick = NextRandom(ref prng) % 5UL;
        if (pick < 2UL)
        {
            return unauthorizedPersonas[(int)(NextRandom(ref prng) % (ulong)unauthorizedPersonas.Count)];
        }

        return SecurityPersonaDescriptor.AuthorizedOwner;
    }

    private string? BuildWalkRequestBody(
        ILogger activeLogger,
        MApiSecurityEndpointNode endpoint,
        string? pooledId,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds,
        ref ulong prng,
        SimulationExecutionState state,
        SecurityPersonaDescriptor? persona = null)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "PUT" or "PATCH"))
        {
            return null;
        }

        ProducerTagMode learnedMode = state.GetProducerTagMode(endpoint.EndpointId);
        string baseJson = BuildProducerBodyJson(
            endpoint,
            branchSeeds,
            state,
            persona: persona,
            compactTag: learnedMode == ProducerTagMode.Compact,
            disableUniqueTag: learnedMode == ProducerTagMode.Untagged) ?? "{}";
        try
        {
            JsonObject obj = JsonNode.Parse(baseJson)?.AsObject() ?? new JsonObject();

            if (!string.IsNullOrWhiteSpace(pooledId))
            {
                foreach (string key in obj.Select(static kv => kv.Key).ToList())
                {
                    if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase)
                        || key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        || (key.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
                            && !key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                            && !key.Contains("signing", StringComparison.OrdinalIgnoreCase)))
                    {
                        obj[key] = pooledId;
                    }
                }
            }

            if (branchSeeds is not null
                && branchSeeds.TryGetValue(endpoint.EndpointId, out EndpointBranchSeedCorpus? corpus)
                && corpus.StringSeeds.Count > 0
                && (NextRandom(ref prng) & 1UL) == 0UL)
            {
                string seedVal = corpus.StringSeeds[(int)(NextRandom(ref prng) % (ulong)corpus.StringSeeds.Count)];
                foreach (KeyValuePair<string, JsonNode?> kv in obj.ToList())
                {
                    if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out _)
                        && !kv.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                        && !kv.Key.Contains("Email", StringComparison.OrdinalIgnoreCase))
                    {
                        obj[kv.Key] = seedVal;
                        break;
                    }
                }
            }

            return obj.ToJsonString();
        }
        catch (JsonException ex)
        {
            activeLogger.LogDebug(
                ex,
                "[CombinatorialFlowMatrixRunner] BuildWalkRequestBody fell back to baseline JSON for {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
            return baseJson;
        }
    }

    private static ulong NextRandom(ref ulong state)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        return state * 0x2545F4914F6CDD1DUL;
    }

    private static IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? GetBranchSeeds(SimulationExecutionState state)
    {
        if (state.Context.HostContext.Properties.TryGetValue(IlBranchSeedExtractor.BranchSeedsPropertyKey, out object? raw)
            && raw is IReadOnlyDictionary<string, EndpointBranchSeedCorpus> typed)
        {
            return typed;
        }

        IlBranchSeedExtractor extractor = new();
        Dictionary<string, EndpointBranchSeedCorpus> extracted = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiSecurityEndpointNode endpoint in state.Context.Graph.Endpoints)
        {
            EndpointBranchSeedCorpus corpus = extractor.Extract(endpoint, state.Context.HostContext.Services);
            if (corpus.HasAnySeeds || corpus.ParsedEnumTypes.Count > 0)
            {
                extracted[endpoint.EndpointId] = corpus;
            }
        }

        state.Context.HostContext.Properties[IlBranchSeedExtractor.BranchSeedsPropertyKey] = extracted;
        return extracted;
    }

    private static TimeSpan NormalizeTimeBudget(TimeSpan budget)
        => budget > TimeSpan.Zero ? budget : DefaultTimeBudget;

    private static bool IsInfrastructureHealthRoute(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = routeTemplate.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return string.Equals(normalized, "/health", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/health", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/ready", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record StepExecutionResult(
        SecurityFlowStepRecord Record,
        string ResponseBody,
        string? LocationHeader,
        bool SkippedUnsupported,
        string? ProbeId = null,
        bool HitVirtualGrpc = false,
        bool TriggeredOutboundBlock = false,
        IReadOnlyList<Mesh.CapturedGrpcCallRecord>? VirtualGrpcCalls = null,
        string? CorrelationId = null,
        string? ContentType = null,
        IReadOnlyList<MeshHttpCallRecord>? PeerCalls = null,
        string? AppliedAuthorizationHeader = null,
        string? AppliedTenantHeader = null,
        IReadOnlyList<PeerSqlWriteEventRecord>? LocalSqlWriteEvents = null,
        string? EndpointId = null,
        IReadOnlyList<string>? LocalSqlReadTables = null,
        bool ReverifiedOn401 = false,
        bool LocalSqlHasTenantPredicate = false,
        IReadOnlyList<string>? LocalSqlWriteTables = null,
        int LocalSqlReadCount = 0,
        int LocalSqlWriteCount = 0,
        bool LocalSqlHasTenantInsert = false,
        IReadOnlyList<string>? LocalSqlWhereParameterValues = null,
        IReadOnlyList<string>? LocalSqlInsertParameterValues = null,
        bool IsTransientRejection = false,
        int TransientRetryCount = 0)
    {
        public int StatusCode => Record.StatusCode;

        public IReadOnlyList<MeshHttpCallRecord> PeerCalls { get; init; } = PeerCalls ?? [];

        public IReadOnlyList<PeerSqlWriteEventRecord> LocalSqlWriteEvents { get; init; } = LocalSqlWriteEvents ?? [];

        public IReadOnlyList<string> LocalSqlReadTables { get; init; } = LocalSqlReadTables ?? [];

        public IReadOnlyList<string> LocalSqlWriteTables { get; init; } = LocalSqlWriteTables ?? [];

        public IReadOnlyList<string> LocalSqlWhereParameterValues { get; init; } = LocalSqlWhereParameterValues ?? [];

        public IReadOnlyList<string> LocalSqlInsertParameterValues { get; init; } = LocalSqlInsertParameterValues ?? [];

        public bool IsSuccess => !SkippedUnsupported
            && StatusCode is >= 200 and <= 299
            && !ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(ResponseBody, out _);
    }

    private sealed class MutableChainTypeStats(string chainType)
    {
        public string ChainType { get; } = chainType;

        public int Attempted { get; set; }

        public int Completed { get; set; }

        public int Evaluated { get; set; }

        public int Pass { get; set; }

        public int Fail { get; set; }

        public int NotEvaluated { get; set; }

        public int BudgetExhausted { get; set; }

        public string? SkipReason { get; set; }

        public FlowChainTypeStats ToImmutable() => new(
            ChainType,
            Attempted,
            Completed,
            Evaluated,
            Pass,
            Fail,
            NotEvaluated,
            BudgetExhausted,
            SkipReason);
    }

    private static async Task EnsureOwnerCreatedBaselineCachedAsync(
        SimulationExecutionState state,
        string resourceFamily,
        ResourceFamilyGroup? family,
        string entityId,
        StepExecutionResult? createStep,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(resourceFamily) || string.IsNullOrWhiteSpace(entityId))
        {
            return;
        }

        if (state.TryGetOwnerCreatedBaselineRow(resourceFamily, out _, out FlowEntityRowSnapshot? existingSnap)
            && existingSnap is { Found: true })
        {
            return;
        }

        IReadOnlyCollection<string>? observedTables = createStep is not null
            ? state.MergeObservedTables(family, createStep)
            : (family is not null ? state.GetObservedTablesForFamily(family) : null);

        FlowEntityRowSnapshot captured = await FlowDataStateOracle
            .CaptureEntityRowSnapshotAsync(
                state.Context.HostContext.Services,
                entityId,
                resourceFamily,
                state.Logger,
                cancellationToken,
                observedSqlTables: observedTables,
                explicitTableMappings: state.ResourceTableMappings,
                includeTableUniqueness: false)
            .ConfigureAwait(false);
        if (captured.Found)
        {
            state.SetOwnerCreatedBaselineRow(resourceFamily, entityId, captured);
        }
    }

    private static async Task<(string? EntityId, FlowEntityRowSnapshot? Snapshot)> TryResolveCachedOrPooledAttackerBaselineAsync(
        SimulationExecutionState state,
        string resourceFamily,
        ResourceFamilyGroup? family,
        SecurityPersonaDescriptor persona,
        CancellationToken cancellationToken)
    {
        if (state.TryGetAttackerBaselineRow(resourceFamily, persona, out string? cachedId, out FlowEntityRowSnapshot? cachedSnap)
            && cachedSnap is { Found: true })
        {
            return (cachedId, cachedSnap);
        }

        string? pooledId = state.ValuePool.GetLatestOwnedId(resourceFamily, persona);
        if (string.IsNullOrWhiteSpace(pooledId))
        {
            return (cachedId, cachedSnap);
        }

        FlowEntityRowSnapshot captured = await FlowDataStateOracle
            .CaptureEntityRowSnapshotAsync(
                state.Context.HostContext.Services,
                pooledId,
                resourceFamily,
                state.Logger,
                cancellationToken,
                observedSqlTables: family is not null ? state.GetObservedTablesForFamily(family) : null,
                explicitTableMappings: state.ResourceTableMappings,
                includeTableUniqueness: false)
            .ConfigureAwait(false);
        if (captured.Found)
        {
            state.SetAttackerBaselineRow(resourceFamily, persona, pooledId, captured);
            return (pooledId, captured);
        }

        return (pooledId, cachedSnap);
    }

    private sealed class SimulationExecutionState
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly TimeSpan _timeBudget;
        private readonly int _maxRequests;
        private readonly int _reservedC5Requests;
        private int _c5BudgetReserved;
        private readonly HashSet<string> _emittedKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MutableChainTypeStats> _statsByType = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<string>> _rawSeededResourceIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _baseline403Keys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _ownerControlResults = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _ownerControlLock = new();
        private readonly Dictionary<string, List<string>> _observedProducerTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _observedFamilyTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _observedTablesLock = new();
        private readonly Dictionary<string, HashSet<string>> _declaredImmutableFieldsByResource = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _declaredMutableUserReferenceFieldsByResource = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sharedTenantResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> _personaRoleIds = [];
        private readonly Dictionary<SecurityPersonaDescriptor, string> _personaOperationalCheckEndpoints = [];
        private readonly Dictionary<SecurityPersonaDescriptor, MutablePersonaOperationalState> _personaOperationalStates = [];
        private readonly object _personaOperationalLock = new();
        private readonly Dictionary<(SecurityPersonaDescriptor Persona, string EndpointKey), SecurityPersonaResourceCapabilityRecord> _personaEndpointCapabilities = [];
        private readonly Dictionary<SecurityPersonaDescriptor, SecurityPersonaResourceCapabilityRecord> _tenantScopedBusinessCapabilities = [];
        private readonly Dictionary<string, MutableEndpointOwnershipCoverage> _endpointOwnershipCoverage = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _capabilityLock = new();
        private readonly bool _hasObservableDbContext;
        private int _observedSqlActivity;
        private int _observedBearerAuthHeader;
        private int _c5ObservedLiveRevocationFlip;
        private readonly List<string> _oracleRecordChainTypes = [];
        private readonly Dictionary<string, string> _resourceTableMappings = new(StringComparer.OrdinalIgnoreCase);
        private bool _isPreflightComplete;
        private readonly object _prngLock = new();
        private ulong _prngState;
        private int _probesExecuted;
        private int _creationSequence;
        private readonly object _personaKnowledgeLock = new();
        private readonly Dictionary<SecurityPersonaDescriptor, HashSet<string>> _personaKnownEntityIds = [];
        private readonly Dictionary<SecurityPersonaDescriptor, HashSet<string>> _personaKnownFieldValues = [];
        private readonly Dictionary<SecurityPersonaDescriptor, string> _personaKnownTenantIds = [];
        private readonly Dictionary<SecurityPersonaDescriptor, string> _personaKnownUserIds = [];
        private readonly Dictionary<(string ResourceFamily, SecurityPersonaDescriptor Persona), (string EntityId, FlowEntityRowSnapshot Snapshot)> _attackerBaselineRows = [];
        private readonly ConcurrentDictionary<string, ProducerTagMode> _producerTagModeByEndpoint = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _untaggedEntityIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _victimExclusiveFieldValuesByEntityId = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _issuedOwnerCreationTags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _issuedOwnerTaggedValues = new(StringComparer.OrdinalIgnoreCase);

        public SimulationExecutionState(
            SecurityScenarioContext context,
            MuonroiSecurityTestOptions options,
            ILogger logger,
            ulong seed,
            TimeSpan timeBudget,
            int maxRequests,
            int maxFlowDepth,
            ResourceValuePool valuePool,
            ScopedEfSqlAuditListener sqlAuditListener,
            ResourceFlowGraph flowGraph)
        {
            Context = context;
            Options = options;
            Logger = logger;
            Seed = seed;
            _prngState = seed ^ 0xD1B54A32D192ED03UL;
            _timeBudget = timeBudget;
            _maxRequests = maxRequests;
            MaxFlowDepth = maxFlowDepth;
            ValuePool = valuePool;
            SqlAuditListener = sqlAuditListener;
            FlowGraph = flowGraph;
            _hasObservableDbContext = HasAnyObservableRelationalDbContext(
                context.HostContext.Services,
                logger);

            foreach (string chainType in AllChainTypes)
            {
                _statsByType[chainType] = new MutableChainTypeStats(chainType);
            }

            MergeDeclaredImmutableFields(options.DeclaredImmutableFieldsByResource);
            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.DeclaredImmutableFieldsByResource, out object? rawImmutable)
                && rawImmutable is IReadOnlyDictionary<string, IReadOnlySet<string>> propImmutable)
            {
                MergeDeclaredImmutableFields(propImmutable);
            }

            MergeDeclaredMutableUserReferenceFields(options.DeclaredMutableUserReferenceFieldsByResource);
            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.DeclaredMutableUserReferenceFieldsByResource, out object? rawMutableUserRef)
                && rawMutableUserRef is IReadOnlyDictionary<string, IReadOnlySet<string>> propMutableUserRef)
            {
                MergeDeclaredMutableUserReferenceFields(propMutableUserRef);
            }

            foreach (string shared in options.SharedTenantResources)
            {
                if (!string.IsNullOrWhiteSpace(shared))
                {
                    _sharedTenantResources.Add(NormalizeResourceKey(shared));
                }
            }

            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.SharedTenantResources, out object? rawShared)
                && rawShared is IEnumerable<string> propShared)
            {
                foreach (string shared in propShared)
                {
                    if (!string.IsNullOrWhiteSpace(shared))
                    {
                        _sharedTenantResources.Add(NormalizeResourceKey(shared));
                    }
                }
            }

            foreach ((SecurityPersonaDescriptor persona, IReadOnlyList<string> roleIds) in options.PersonaRoleIds)
            {
                if (roleIds is { Count: > 0 })
                {
                    _personaRoleIds[persona] = roleIds;
                }
            }

            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.PersonaRoleIds, out object? rawRoles)
                && rawRoles is IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> propRoles)
            {
                foreach ((SecurityPersonaDescriptor persona, IReadOnlyList<string> roleIds) in propRoles)
                {
                    if (roleIds is { Count: > 0 })
                    {
                        _personaRoleIds[persona] = roleIds;
                    }
                }
            }

            foreach ((string key, string val) in options.ResourceTableMappings)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                {
                    _resourceTableMappings[key.Trim()] = val.Trim();
                }
            }

            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.ResourceTableMappings, out object? rawMappings)
                && rawMappings is IReadOnlyDictionary<string, string> propMappings)
            {
                foreach ((string key, string val) in propMappings)
                {
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                    {
                        _resourceTableMappings[key.Trim()] = val.Trim();
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(options.TokenRevocationEndpointId))
            {
                TokenRevocationEndpointId = options.TokenRevocationEndpointId.Trim();
            }
            else if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.TokenRevocationEndpointId, out object? rawRevokeEndpoint)
                && rawRevokeEndpoint is string revokeEndpointStr
                && !string.IsNullOrWhiteSpace(revokeEndpointStr))
            {
                TokenRevocationEndpointId = revokeEndpointStr.Trim();
            }

            bool c5MayRun = maxFlowDepth >= 2
                && context.AuthAdapter is not null
                && (!string.IsNullOrWhiteSpace(TokenRevocationEndpointId)
                    || context.Graph.Endpoints.Any(IsAuthenticatedEndpoint));
            if (_maxRequests >= 40 && c5MayRun)
            {
                _reservedC5Requests = Math.Min(30, _maxRequests / 10);
                _c5BudgetReserved = _reservedC5Requests > 0 ? 1 : 0;
            }

            foreach ((SecurityPersonaDescriptor persona, string endpointSpec) in options.PersonaOperationalCheckEndpoints)
            {
                if (!string.IsNullOrWhiteSpace(endpointSpec))
                {
                    _personaOperationalCheckEndpoints[persona] = endpointSpec.Trim();
                }
            }

            if (context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.PersonaOperationalCheckEndpoints, out object? rawCheckEndpoints)
                && rawCheckEndpoints is IReadOnlyDictionary<SecurityPersonaDescriptor, string> propCheckEndpoints)
            {
                foreach ((SecurityPersonaDescriptor persona, string endpointSpec) in propCheckEndpoints)
                {
                    if (!string.IsNullOrWhiteSpace(endpointSpec))
                    {
                        _personaOperationalCheckEndpoints[persona] = endpointSpec.Trim();
                    }
                }
            }
        }

        public bool IsPreflightComplete => Volatile.Read(ref _isPreflightComplete);

        public void MarkPreflightComplete() => Volatile.Write(ref _isPreflightComplete, true);

        public bool TryGetPersonaOperationalCheckEndpoint(SecurityPersonaDescriptor persona, out string? endpointSpec)
            => _personaOperationalCheckEndpoints.TryGetValue(persona, out endpointSpec);

        public void RecordPersonaPreflightSuccess(
            SecurityPersonaDescriptor persona,
            MApiSecurityEndpointNode probeEndpoint,
            string probeUrl,
            Func<string?>? probeBodyFactory,
            int observedStatusCode)
        {
            lock (_personaOperationalLock)
            {
                MutablePersonaOperationalState entry = GetOrCreatePersonaStateLocked(persona);
                entry.PreflightRecorded = true;
                entry.IsOperational = true;
                entry.ProbeEndpointId = probeEndpoint.EndpointId;
                entry.ProbeEndpointNode = probeEndpoint;
                entry.ProbeUrl = probeUrl;
                entry.ProbeBodyFactory = probeBodyFactory;
                entry.ObservedStatusCode = observedStatusCode;
                entry.Reason = "OperationalVerified2xx";
            }
        }

        public void RecordPersonaPreflightFailure(
            SecurityPersonaDescriptor persona,
            string? probeEndpointId,
            int observedStatusCode,
            string reason)
        {
            lock (_personaOperationalLock)
            {
                MutablePersonaOperationalState entry = GetOrCreatePersonaStateLocked(persona);
                entry.PreflightRecorded = true;
                entry.IsOperational = false;
                entry.ProbeEndpointId = probeEndpointId;
                entry.ObservedStatusCode = observedStatusCode;
                entry.Reason = reason;
            }
        }

        public bool TryGetPersonaPreflightProbe(
            SecurityPersonaDescriptor persona,
            out MApiSecurityEndpointNode? probeEndpoint,
            out string? probeUrl,
            out Func<string?>? probeBodyFactory)
        {
            lock (_personaOperationalLock)
            {
                if (_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry)
                    && entry.ProbeEndpointNode is not null
                    && !string.IsNullOrWhiteSpace(entry.ProbeUrl))
                {
                    probeEndpoint = entry.ProbeEndpointNode;
                    probeUrl = entry.ProbeUrl;
                    probeBodyFactory = entry.ProbeBodyFactory;
                    return true;
                }
            }

            probeEndpoint = null;
            probeUrl = null;
            probeBodyFactory = null;
            return false;
        }

        public void MarkPersonaFailedMidRun(
            SecurityPersonaDescriptor persona,
            string? probeEndpointId,
            int observedStatusCode)
        {
            lock (_personaOperationalLock)
            {
                MutablePersonaOperationalState entry = GetOrCreatePersonaStateLocked(persona);
                entry.PreflightRecorded = true;
                entry.IsOperational = false;
                entry.FailedMidRun = true;
                if (!string.IsNullOrWhiteSpace(probeEndpointId))
                {
                    entry.ProbeEndpointId = probeEndpointId;
                }

                entry.ObservedStatusCode = observedStatusCode;
                entry.Reason = "SessionExpiredOrRevokedMidRun";
            }
        }

        public void SetPersonaOperationalWarning(SecurityPersonaDescriptor persona, string warning)
        {
            if (string.IsNullOrWhiteSpace(warning))
            {
                return;
            }

            lock (_personaOperationalLock)
            {
                MutablePersonaOperationalState entry = GetOrCreatePersonaStateLocked(persona);
                entry.Warning = warning;
            }
        }

        public void RecordPersonaHttpStatus(SecurityPersonaDescriptor persona, int statusCode)
        {
            if (statusCode <= 0)
            {
                return;
            }

            lock (_personaOperationalLock)
            {
                MutablePersonaOperationalState entry = GetOrCreatePersonaStateLocked(persona);
                entry.TotalObservedRequests++;
                if (statusCode == StatusCodes.Status401Unauthorized)
                {
                    entry.Observed401Count++;
                }
            }
        }

        public bool IsPersonaOperational(SecurityPersonaDescriptor persona)
        {
            lock (_personaOperationalLock)
            {
                return !_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry)
                    || entry.IsOperational;
            }
        }

        public int GetPersonaObservedStatusCode(SecurityPersonaDescriptor persona)
        {
            lock (_personaOperationalLock)
            {
                return _personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry)
                    ? entry.ObservedStatusCode
                    : 0;
            }
        }

        public string FormatPersonaOperationalDiagnostics(SecurityPersonaDescriptor persona)
        {
            lock (_personaOperationalLock)
            {
                if (_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry))
                {
                    string probeEp = string.IsNullOrWhiteSpace(entry.ProbeEndpointId) ? "none" : entry.ProbeEndpointId;
                    string failedMidRunPart = entry.FailedMidRun ? "; FailedMidRun=True" : string.Empty;
                    string only401Part = entry.OnlyReceived401AcrossRun ? "; OnlyReceived401AcrossRun=True" : string.Empty;
                    return $"PreflightProbeEndpoint={probeEp}; PreflightStatusCode={entry.ObservedStatusCode}; PreflightReason={entry.Reason}{failedMidRunPart}{only401Part}";
                }
            }

            return "PreflightProbeEndpoint=none; PreflightStatusCode=0; PreflightReason=NotOperational";
        }

        public void EnforceAttacker401OnlyInvariant()
        {
            List<SecurityPersonaDescriptor> only401Personas = [];

            lock (_personaOperationalLock)
            {
                foreach (SecurityPersonaDescriptor persona in OperationalPreflightPersonas)
                {
                    if (!IsAttackerPersona(persona))
                    {
                        continue;
                    }

                    if (_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry)
                        && entry.TotalObservedRequests >= 1
                        && entry.Observed401Count == entry.TotalObservedRequests)
                    {
                        entry.PreflightRecorded = true;
                        entry.IsOperational = false;
                        entry.OnlyReceived401AcrossRun = true;
                        if (string.IsNullOrWhiteSpace(entry.Reason)
                            || string.Equals(entry.Reason, "OperationalVerified2xx", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.Reason = "AllObservedResponsesReturned401";
                        }

                        if (entry.ObservedStatusCode == 0)
                        {
                            entry.ObservedStatusCode = StatusCodes.Status401Unauthorized;
                        }

                        only401Personas.Add(persona);
                    }
                }
            }

            if (only401Personas.Count == 0)
            {
                return;
            }

            foreach (SecurityPersonaDescriptor persona in only401Personas)
            {
                string personaName = persona.ToString();
                string diag = FormatPersonaOperationalDiagnostics(persona);

                for (int i = 0; i < OracleVerifications.Count; i++)
                {
                    SecurityOracleVerificationRecord rec = OracleVerifications[i];
                    if (!string.Equals(rec.Persona, personaName, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(rec.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string updatedDetails = string.IsNullOrWhiteSpace(rec.Details)
                        ? diag
                        : rec.Details.Contains("PreflightReason=", StringComparison.OrdinalIgnoreCase)
                            ? rec.Details
                            : $"{rec.Details}; {diag}";

                    OracleVerifications[i] = rec with
                    {
                        Outcome = "NotEvaluated",
                        Reason = "AttackerPersonaNotOperational",
                        Details = EnsureInferenceSourceTag(updatedDetails, SecurityFlowInferenceSources.ObservedRuntime)
                    };

                    if (i < _oracleRecordChainTypes.Count)
                    {
                        MutableChainTypeStats stats = GetOrCreateStats(_oracleRecordChainTypes[i]);
                        if (stats.Pass > 0)
                        {
                            stats.Pass--;
                        }

                        if (stats.Evaluated > 0)
                        {
                            stats.Evaluated--;
                        }

                        stats.NotEvaluated++;
                        if (FlowChainsEvaluated > 0)
                        {
                            FlowChainsEvaluated--;
                        }
                    }
                }
            }
        }

        public IReadOnlyList<SecurityPersonaOperationalStatusRecord> BuildPersonaOperationalStatusSnapshot()
        {
            lock (_personaOperationalLock)
            {
                List<SecurityPersonaOperationalStatusRecord> result = [];
                foreach (SecurityPersonaDescriptor persona in OperationalPreflightPersonas)
                {
                    if (_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry)
                        && entry.PreflightRecorded)
                    {
                        result.Add(new SecurityPersonaOperationalStatusRecord(
                            Persona: persona.ToString(),
                            IsOperational: entry.IsOperational,
                            ProbeEndpointId: entry.ProbeEndpointId,
                            ObservedStatusCode: entry.ObservedStatusCode,
                            Reason: entry.Reason,
                            OnlyReceived401AcrossRun: entry.OnlyReceived401AcrossRun,
                            FailedMidRun: entry.FailedMidRun,
                            Warning: entry.Warning));
                    }
                }

                return result;
            }
        }

        private MutablePersonaOperationalState GetOrCreatePersonaStateLocked(SecurityPersonaDescriptor persona)
        {
            if (!_personaOperationalStates.TryGetValue(persona, out MutablePersonaOperationalState? entry))
            {
                entry = new MutablePersonaOperationalState(persona);
                _personaOperationalStates[persona] = entry;
            }

            return entry;
        }

        private sealed class MutablePersonaOperationalState(SecurityPersonaDescriptor persona)
        {
            public SecurityPersonaDescriptor Persona { get; } = persona;

            public bool PreflightRecorded { get; set; }

            public bool IsOperational { get; set; } = true;

            public string? ProbeEndpointId { get; set; }

            public MApiSecurityEndpointNode? ProbeEndpointNode { get; set; }

            public string? ProbeUrl { get; set; }

            public Func<string?>? ProbeBodyFactory { get; set; }

            public int ObservedStatusCode { get; set; }

            public string Reason { get; set; } = "OperationalVerified2xx";

            public bool OnlyReceived401AcrossRun { get; set; }

            public bool FailedMidRun { get; set; }

            public string? Warning { get; set; }

            public int TotalObservedRequests { get; set; }

            public int Observed401Count { get; set; }
        }

        public string? TokenRevocationEndpointId { get; }

        public ResourceFlowGraph FlowGraph { get; }

        public bool HasObservableDbContext => _hasObservableDbContext;

        public bool HasObservedAnySql => Volatile.Read(ref _observedSqlActivity) != 0;

        public bool ObservedBearerAuthHeader => Volatile.Read(ref _observedBearerAuthHeader) != 0;

        public bool C5ObservedLiveRevocationFlip
        {
            get => Volatile.Read(ref _c5ObservedLiveRevocationFlip) != 0;
            set => Volatile.Write(ref _c5ObservedLiveRevocationFlip, value ? 1 : 0);
        }

        public void MarkObservedSqlActivity() => Volatile.Write(ref _observedSqlActivity, 1);

        public void MarkObservedBearerAuthHeader() => Volatile.Write(ref _observedBearerAuthHeader, 1);

        private sealed class MutableEndpointOwnershipCoverage(string endpointId)
        {
            public string EndpointId { get; } = endpointId;

            public bool AnyAttackerAttempted { get; set; }

            public bool HasConfirmedFail { get; set; }

            public bool HasProvenOwnershipPass { get; set; }

            public bool HasUnverifiedOrBlockedAttacker { get; set; }
        }

        public bool TryGetPersonaEndpointCapability(
            SecurityPersonaDescriptor persona,
            string endpointId,
            out SecurityPersonaResourceCapabilityRecord? record)
        {
            string key = NormalizeEndpointCapabilityKey(endpointId);
            lock (_capabilityLock)
            {
                return _personaEndpointCapabilities.TryGetValue((persona, key), out record);
            }
        }

        public void RecordPersonaEndpointCapability(
            SecurityPersonaDescriptor persona,
            string endpointId,
            SecurityPersonaResourceCapabilityRecord record)
        {
            string key = NormalizeEndpointCapabilityKey(endpointId);
            SecurityPersonaResourceCapabilityRecord normalizedRecord = string.IsNullOrWhiteSpace(record.EndpointId)
                ? record with { EndpointId = endpointId.Trim() }
                : record;
            lock (_capabilityLock)
            {
                if (_personaEndpointCapabilities.TryGetValue((persona, key), out SecurityPersonaResourceCapabilityRecord? existing)
                    && existing.IsCapable
                    && !normalizedRecord.IsCapable)
                {
                    return;
                }

                _personaEndpointCapabilities[(persona, key)] = normalizedRecord;
            }
        }

        public bool TryGetTenantScopedBusinessCapability(
            SecurityPersonaDescriptor persona,
            out SecurityPersonaResourceCapabilityRecord? record)
        {
            lock (_capabilityLock)
            {
                return _tenantScopedBusinessCapabilities.TryGetValue(persona, out record);
            }
        }

        public void RecordTenantScopedBusinessCapability(
            SecurityPersonaDescriptor persona,
            SecurityPersonaResourceCapabilityRecord record)
        {
            lock (_capabilityLock)
            {
                if (_tenantScopedBusinessCapabilities.TryGetValue(persona, out SecurityPersonaResourceCapabilityRecord? existing)
                    && existing.IsCapable
                    && !record.IsCapable)
                {
                    return;
                }

                _tenantScopedBusinessCapabilities[persona] = record;
            }
        }

        public void RecordEndpointOwnershipOutcome(
            string endpointId,
            SecurityPersonaDescriptor persona,
            string outcome,
            string reason)
        {
            if (string.IsNullOrWhiteSpace(endpointId) || !IsAttackerPersona(persona))
            {
                return;
            }

            string trimmed = endpointId.Trim();
            lock (_capabilityLock)
            {
                if (!_endpointOwnershipCoverage.TryGetValue(trimmed, out MutableEndpointOwnershipCoverage? cov))
                {
                    cov = new MutableEndpointOwnershipCoverage(trimmed);
                    _endpointOwnershipCoverage[trimmed] = cov;
                }

                cov.AnyAttackerAttempted = true;
                if (string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase))
                {
                    cov.HasConfirmedFail = true;
                }
                else if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && persona != SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                {
                    cov.HasProvenOwnershipPass = true;
                }
                else if (string.Equals(reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reason, "AttackerControlEntityCreationFailed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reason, "RoleDenied", StringComparison.OrdinalIgnoreCase))
                {
                    cov.HasUnverifiedOrBlockedAttacker = true;
                }
            }
        }

        public IReadOnlyList<string> BuildOwnershipUnverifiedEndpointsSnapshot()
        {
            lock (_capabilityLock)
            {
                return _endpointOwnershipCoverage.Values
                    .Where(static c => c.AnyAttackerAttempted
                        && !c.HasConfirmedFail
                        && !c.HasProvenOwnershipPass
                        && c.HasUnverifiedOrBlockedAttacker)
                    .Select(static c => c.EndpointId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public IReadOnlyList<SecurityPersonaResourceCapabilityRecord> BuildPersonaEndpointCapabilitiesSnapshot()
        {
            lock (_capabilityLock)
            {
                return _personaEndpointCapabilities.Values
                    .OrderBy(static c => c.Persona, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static c => c.EndpointId, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static c => c.ResourceFamily, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        private static string NormalizeEndpointCapabilityKey(string endpointId)
        {
            return string.IsNullOrWhiteSpace(endpointId)
                ? string.Empty
                : endpointId.Trim().ToUpperInvariant();
        }

        public SecurityScenarioContext Context { get; }

        public MuonroiSecurityTestOptions Options { get; }

        public ILogger Logger { get; }

        public ulong Seed { get; }

        public int MaxFlowDepth { get; }

        public ResourceValuePool ValuePool { get; }

        public ScopedEfSqlAuditListener SqlAuditListener { get; }

        public IReadOnlyDictionary<string, string> ResourceTableMappings => _resourceTableMappings;

        public IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> PersonaRoleIdsMap => _personaRoleIds;

        public ulong NextDeterministicRandom()
        {
            lock (_prngLock)
            {
                return NextRandom(ref _prngState);
            }
        }

        public Guid NextDeterministicGuid()
        {
            ulong hi = NextDeterministicRandom();
            ulong lo = NextDeterministicRandom();
            Span<byte> bytes = stackalloc byte[16];
            BitConverter.TryWriteBytes(bytes[..8], hi);
            BitConverter.TryWriteBytes(bytes[8..], lo);
            // Set RFC 4122 version 4 and variant bits for valid deterministic GUID formatting.
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            return new Guid(bytes);
        }

        public string NextDeterministicHex(int length)
        {
            if (length <= 0)
            {
                return string.Empty;
            }

            StringBuilder sb = new(length + 16);
            while (sb.Length < length)
            {
                sb.Append(NextDeterministicRandom().ToString("x16", CultureInfo.InvariantCulture));
            }

            return sb.ToString(0, length);
        }

        public ProducerTagMode GetProducerTagMode(string endpointId)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                return ProducerTagMode.Normal;
            }

            return _producerTagModeByEndpoint.TryGetValue(endpointId.Trim(), out ProducerTagMode mode)
                ? mode
                : ProducerTagMode.Normal;
        }

        public void SetProducerTagMode(string endpointId, ProducerTagMode mode)
        {
            if (!string.IsNullOrWhiteSpace(endpointId))
            {
                _producerTagModeByEndpoint[endpointId.Trim()] = mode;
            }
        }

        public void MarkEntityCreatedWithoutUniqueTag(string? entityId)
        {
            if (!string.IsNullOrWhiteSpace(entityId))
            {
                _untaggedEntityIds[entityId.Trim()] = 1;
            }
        }

        public bool IsEntityCreatedWithoutUniqueTag(string? entityId)
        {
            return !string.IsNullOrWhiteSpace(entityId)
                && _untaggedEntityIds.ContainsKey(entityId.Trim());
        }

        public string NextCreationTag(SecurityPersonaDescriptor? persona = null)
        {
            int seq = Interlocked.Increment(ref _creationSequence);
            string personaPrefix = persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => "ow",
                SecurityPersonaDescriptor.CrossTenantAttacker => "ct",
                SecurityPersonaDescriptor.IntraTenantNonOwner => "it",
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => "ir",
                SecurityPersonaDescriptor.RevokedToken => "rv",
                SecurityPersonaDescriptor.Anonymous => "an",
                _ => "gn"
            };
            return $"{personaPrefix}{(seq & 0xFF):x2}{NextDeterministicHex(2)}";
        }

        public string NextCompactCreationTag(SecurityPersonaDescriptor? persona = null)
        {
            int seq = Interlocked.Increment(ref _creationSequence);
            int personaNibble = persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => 0x1,
                SecurityPersonaDescriptor.CrossTenantAttacker => 0x2,
                SecurityPersonaDescriptor.IntraTenantNonOwner => 0x3,
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => 0x4,
                SecurityPersonaDescriptor.RevokedToken => 0x5,
                SecurityPersonaDescriptor.Anonymous => 0x6,
                _ => 0x0
            };
            int lowBits = ((seq & 0xFFF) ^ (int)(NextDeterministicRandom() & 0xFFFUL)) & 0xFFF;
            int combined = ((personaNibble & 0xF) << 12) | lowBits;
            return $"v{combined:x4}";
        }

        public void RecordIssuedOwnerCreationTag(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                return;
            }

            string trimmed = tag.Trim();
            string cleanTag = new(trimmed.Where(static c => char.IsLetterOrDigit(c)).ToArray());
            lock (_personaKnowledgeLock)
            {
                if (trimmed.Length >= 3)
                {
                    _issuedOwnerCreationTags.Add(trimmed);
                }

                if (cleanTag.Length >= 3)
                {
                    _issuedOwnerCreationTags.Add(cleanTag);
                }
            }
        }

        public void RecordIssuedOwnerTaggedValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string trimmed = value.Trim();
            if (trimmed.Length < 3)
            {
                return;
            }

            lock (_personaKnowledgeLock)
            {
                _issuedOwnerTaggedValues.Add(trimmed);
            }
        }

        public void RecordVictimExclusiveFieldValuesFromBody(string? entityId, string? requestJsonBody)
        {
            if (string.IsNullOrWhiteSpace(entityId) || string.IsNullOrWhiteSpace(requestJsonBody))
            {
                return;
            }

            string trimmedBody = requestJsonBody.Trim();
            if (!trimmedBody.StartsWith('{') && !trimmedBody.StartsWith('['))
            {
                return;
            }

            List<string> candidateStrings = [];
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmedBody);
                CollectStringScalarsFromElement(doc.RootElement, candidateStrings, depth: 0);
            }
            catch (JsonException ex)
            {
                Logger.LogDebug(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Skipping non-JSON request body while recording victim-exclusive field values for '{EntityId}': {Message}",
                    entityId,
                    ex.Message);
                return;
            }

            if (candidateStrings.Count == 0)
            {
                return;
            }

            string trimmedId = entityId.Trim();
            lock (_personaKnowledgeLock)
            {
                if (_issuedOwnerTaggedValues.Count == 0 && _issuedOwnerCreationTags.Count == 0)
                {
                    return;
                }

                foreach (string candidate in candidateStrings)
                {
                    if (candidate.Length < 3)
                    {
                        continue;
                    }

                    bool isTagged = _issuedOwnerTaggedValues.Contains(candidate);
                    if (!isTagged)
                    {
                        foreach (string tag in _issuedOwnerCreationTags)
                        {
                            if (candidate.Contains(tag, StringComparison.OrdinalIgnoreCase))
                            {
                                isTagged = true;
                                break;
                            }
                        }
                    }

                    if (!isTagged)
                    {
                        continue;
                    }

                    if (!_victimExclusiveFieldValuesByEntityId.TryGetValue(trimmedId, out HashSet<string>? exclusiveSet))
                    {
                        exclusiveSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        _victimExclusiveFieldValuesByEntityId[trimmedId] = exclusiveSet;
                    }

                    exclusiveSet.Add(candidate);
                }
            }
        }

        public IReadOnlySet<string>? GetVictimExclusiveFieldValues(string? entityId)
        {
            if (string.IsNullOrWhiteSpace(entityId))
            {
                return null;
            }

            lock (_personaKnowledgeLock)
            {
                return _victimExclusiveFieldValuesByEntityId.TryGetValue(entityId.Trim(), out HashSet<string>? values)
                    && values.Count > 0
                    ? new HashSet<string>(values, StringComparer.OrdinalIgnoreCase)
                    : null;
            }
        }

        private static void CollectStringScalarsFromElement(JsonElement element, List<string> results, int depth)
        {
            if (depth > 5)
            {
                return;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                {
                    string? str = element.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(str))
                    {
                        results.Add(str);
                    }

                    break;
                }
                case JsonValueKind.Array:
                {
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CollectStringScalarsFromElement(item, results, depth + 1);
                    }

                    break;
                }
                case JsonValueKind.Object:
                {
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        CollectStringScalarsFromElement(prop.Value, results, depth + 1);
                    }

                    break;
                }
            }
        }

        public void RecordPersonaIdentity(SecurityPersonaDescriptor persona, string? tenantId, string? userId)
        {
            lock (_personaKnowledgeLock)
            {
                if (!string.IsNullOrWhiteSpace(tenantId))
                {
                    _personaKnownTenantIds[persona] = tenantId.Trim();
                }

                if (!string.IsNullOrWhiteSpace(userId))
                {
                    _personaKnownUserIds[persona] = userId.Trim();
                }
            }
        }

        public void RecordPersonaOwnEntityValues(
            SecurityPersonaDescriptor persona,
            string? entityId,
            string? requestJsonBody,
            string? responseJsonBody = null,
            FlowEntityRowSnapshot? snapshot = null)
        {
            lock (_personaKnowledgeLock)
            {
                if (!_personaKnownEntityIds.TryGetValue(persona, out HashSet<string>? ids))
                {
                    ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _personaKnownEntityIds[persona] = ids;
                }

                if (!_personaKnownFieldValues.TryGetValue(persona, out HashSet<string>? values))
                {
                    values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _personaKnownFieldValues[persona] = values;
                }

                if (!string.IsNullOrWhiteSpace(entityId))
                {
                    ids.Add(entityId.Trim());
                }

                CollectKnownValuesFromJson(requestJsonBody, ids, values, collectIds: false);
                CollectKnownValuesFromJson(responseJsonBody, ids, values, collectIds: true);

                if (snapshot is { Found: true })
                {
                    if (!string.IsNullOrWhiteSpace(snapshot.KeyValue))
                    {
                        ids.Add(snapshot.KeyValue.Trim());
                    }

                    foreach ((string colName, string? colVal) in snapshot.ColumnValues)
                    {
                        if (string.IsNullOrWhiteSpace(colVal) || IsAuditOrConcurrencyColumn(colName))
                        {
                            continue;
                        }

                        string trimmed = colVal.Trim();
                        if (trimmed.Length >= 3
                            && !string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
                        {
                            values.Add(trimmed);
                        }
                    }
                }
            }
        }

        public IReadOnlySet<string> GetPersonaKnownEntityIds(SecurityPersonaDescriptor persona)
        {
            lock (_personaKnowledgeLock)
            {
                return _personaKnownEntityIds.TryGetValue(persona, out HashSet<string>? ids) && ids.Count > 0
                    ? new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        public IReadOnlySet<string> GetPersonaKnownFieldValues(SecurityPersonaDescriptor persona)
        {
            lock (_personaKnowledgeLock)
            {
                return _personaKnownFieldValues.TryGetValue(persona, out HashSet<string>? values) && values.Count > 0
                    ? new HashSet<string>(values, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        public (string? TenantId, string? UserId) GetPersonaIdentity(SecurityPersonaDescriptor persona)
        {
            lock (_personaKnowledgeLock)
            {
                _personaKnownTenantIds.TryGetValue(persona, out string? tenantId);
                _personaKnownUserIds.TryGetValue(persona, out string? userId);

                if (string.IsNullOrWhiteSpace(tenantId))
                {
                    tenantId = persona == SecurityPersonaDescriptor.CrossTenantAttacker
                        ? Context.TenantBId
                        : persona == SecurityPersonaDescriptor.Anonymous
                            ? null
                            : Context.TenantAId;
                }

                if (string.IsNullOrWhiteSpace(userId))
                {
                    userId = persona == SecurityPersonaDescriptor.AuthorizedOwner
                        ? Context.UserAId
                        : persona == SecurityPersonaDescriptor.Anonymous
                            ? null
                            : Context.UserBId;
                }

                return (tenantId, userId);
            }
        }

        public (string? TenantId, string? UserId) GetVictimIdentity()
            => GetPersonaIdentity(SecurityPersonaDescriptor.AuthorizedOwner);

        public void SetOwnerCreatedBaselineRow(
            string resourceFamily,
            string entityId,
            FlowEntityRowSnapshot snapshot)
            => SetAttackerBaselineRow(resourceFamily, SecurityPersonaDescriptor.AuthorizedOwner, entityId, snapshot);

        public bool TryGetOwnerCreatedBaselineRow(
            string resourceFamily,
            out string? entityId,
            out FlowEntityRowSnapshot? snapshot)
            => TryGetAttackerBaselineRow(resourceFamily, SecurityPersonaDescriptor.AuthorizedOwner, out entityId, out snapshot);

        public void SetAttackerBaselineRow(
            string resourceFamily,
            SecurityPersonaDescriptor persona,
            string entityId,
            FlowEntityRowSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(resourceFamily) || string.IsNullOrWhiteSpace(entityId) || snapshot is null)
            {
                return;
            }

            lock (_personaKnowledgeLock)
            {
                _attackerBaselineRows[(resourceFamily.Trim().ToUpperInvariant(), persona)] = (entityId.Trim(), snapshot);
            }
        }

        public bool TryGetAttackerBaselineRow(
            string resourceFamily,
            SecurityPersonaDescriptor persona,
            out string? entityId,
            out FlowEntityRowSnapshot? snapshot)
        {
            if (!string.IsNullOrWhiteSpace(resourceFamily))
            {
                lock (_personaKnowledgeLock)
                {
                    if (_attackerBaselineRows.TryGetValue(
                            (resourceFamily.Trim().ToUpperInvariant(), persona),
                            out (string EntityId, FlowEntityRowSnapshot Snapshot) entry))
                    {
                        entityId = entry.EntityId;
                        snapshot = entry.Snapshot;
                        return true;
                    }
                }
            }

            entityId = null;
            snapshot = null;
            return false;
        }

        private static void CollectKnownValuesFromJson(
            string? json,
            HashSet<string> entityIds,
            HashSet<string> fieldValues,
            bool collectIds)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            string trimmed = json.Trim();
            if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                JsonElement root = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement) ?? doc.RootElement;
                CollectKnownValuesFromElement(root, entityIds, fieldValues, collectIds, depth: 0);
            }
            catch (JsonException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Skipping non-JSON payload while collecting persona known values: {Message}",
                    ex.Message);
            }
        }

        private static void CollectKnownValuesFromElement(
            JsonElement element,
            HashSet<string> entityIds,
            HashSet<string> fieldValues,
            bool collectIds,
            int depth)
        {
            if (depth > 5)
            {
                return;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                {
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        CollectKnownValuesFromElement(item, entityIds, fieldValues, collectIds, depth + 1);
                    }

                    break;
                }
                case JsonValueKind.Object:
                {
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        {
                            CollectKnownValuesFromElement(prop.Value, entityIds, fieldValues, collectIds, depth + 1);
                            continue;
                        }

                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        string? val = prop.Value.GetString()?.Trim();
                        if (string.IsNullOrWhiteSpace(val) || val.Length < 3)
                        {
                            continue;
                        }

                        string normProp = NormalizeFieldIdentifier(prop.Name);
                        if (collectIds
                            && (string.Equals(normProp, "id", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(normProp, "entityid", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(normProp, "recordid", StringComparison.OrdinalIgnoreCase)))
                        {
                            entityIds.Add(val);
                        }

                        if (!IsAuditOrConcurrencyColumn(prop.Name)
                            && !string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
                        {
                            fieldValues.Add(val);
                        }
                    }

                    break;
                }
            }
        }

        public bool TryGetOwnerControlResult(string cacheKey, out bool succeeded)
        {
            lock (_ownerControlLock)
            {
                return _ownerControlResults.TryGetValue(cacheKey, out succeeded);
            }
        }

        public void RecordOwnerControlResult(string cacheKey, bool succeeded)
        {
            lock (_ownerControlLock)
            {
                _ownerControlResults[cacheKey] = succeeded;
            }
        }

        public void RecordObservedInsertTable(string? producerEndpointId, ResourceFamilyGroup family, string tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName)
                || ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(tableName))
            {
                return;
            }

            string trimmed = tableName.Trim();
            lock (_observedTablesLock)
            {
                if (!string.IsNullOrWhiteSpace(producerEndpointId))
                {
                    AddDistinctTable(_observedProducerTables, producerEndpointId.Trim(), trimmed);
                }

                AddDistinctTable(_observedFamilyTables, NormalizeResourceKey(family.ResourceFamily), trimmed);
                if (!string.IsNullOrWhiteSpace(family.SingularName))
                {
                    AddDistinctTable(_observedFamilyTables, NormalizeResourceKey(family.SingularName), trimmed);
                }
            }
        }

        public IReadOnlyCollection<string>? GetObservedTablesForFamily(ResourceFamilyGroup? family, string? producerEndpointId = null)
        {
            List<string> merged = [];
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

            lock (_observedTablesLock)
            {
                if (!string.IsNullOrWhiteSpace(producerEndpointId)
                    && _observedProducerTables.TryGetValue(producerEndpointId.Trim(), out List<string>? byProducer))
                {
                    foreach (string t in byProducer)
                    {
                        if (seen.Add(t))
                        {
                            merged.Add(t);
                        }
                    }
                }

                if (family is not null)
                {
                    if (_observedFamilyTables.TryGetValue(NormalizeResourceKey(family.ResourceFamily), out List<string>? byFamily))
                    {
                        foreach (string t in byFamily)
                        {
                            if (seen.Add(t))
                            {
                                merged.Add(t);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(family.SingularName)
                        && _observedFamilyTables.TryGetValue(NormalizeResourceKey(family.SingularName), out List<string>? bySingular))
                    {
                        foreach (string t in bySingular)
                        {
                            if (seen.Add(t))
                            {
                                merged.Add(t);
                            }
                        }
                    }
                }
            }

            return merged.Count > 0 ? merged : null;
        }

        public IReadOnlyCollection<string>? MergeObservedTables(
            ResourceFamilyGroup? family,
            StepExecutionResult? step = null,
            IEnumerable<StepExecutionResult>? additionalSteps = null)
        {
            HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);

            void AddStep(StepExecutionResult? s)
            {
                if (s is null)
                {
                    return;
                }

                IReadOnlyCollection<string>? peerTables = ExtractObservedSqlTables(s.PeerCalls);
                if (peerTables is not null)
                {
                    foreach (string t in peerTables)
                    {
                        tables.Add(t);
                    }
                }

                foreach (PeerSqlWriteEventRecord ev in s.LocalSqlWriteEvents)
                {
                    if (!string.IsNullOrWhiteSpace(ev.TableName)
                        && !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(ev.TableName))
                    {
                        tables.Add(ev.TableName.Trim());
                    }
                }
            }

            AddStep(step);
            if (additionalSteps is not null)
            {
                foreach (StepExecutionResult extra in additionalSteps)
                {
                    AddStep(extra);
                }
            }

            IReadOnlyCollection<string>? cached = GetObservedTablesForFamily(family, step?.EndpointId);
            if (cached is not null)
            {
                foreach (string t in cached)
                {
                    tables.Add(t);
                }
            }

            return tables.Count > 0 ? tables : null;
        }

        private static void AddDistinctTable(Dictionary<string, List<string>> map, string key, string tableName)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            if (!map.TryGetValue(key, out List<string>? list))
            {
                list = [];
                map[key] = list;
            }

            if (!list.Any(t => string.Equals(t, tableName, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(tableName);
            }
        }

        public IReadOnlySet<string>? ResolveDeclaredImmutableColumns(ResourceFamilyGroup family)
        {
            string normFamily = NormalizeResourceKey(family.ResourceFamily);
            if (_declaredImmutableFieldsByResource.TryGetValue(normFamily, out HashSet<string>? exact) && exact.Count > 0)
            {
                return exact;
            }

            string normSingular = NormalizeResourceKey(family.SingularName);
            if (_declaredImmutableFieldsByResource.TryGetValue(normSingular, out HashSet<string>? singular) && singular.Count > 0)
            {
                return singular;
            }

            return null;
        }

        public IReadOnlySet<string>? ResolveDeclaredMutableUserReferenceColumns(ResourceFamilyGroup family)
        {
            string normFamily = NormalizeResourceKey(family.ResourceFamily);
            if (_declaredMutableUserReferenceFieldsByResource.TryGetValue(normFamily, out HashSet<string>? exact) && exact.Count > 0)
            {
                return exact;
            }

            string normSingular = NormalizeResourceKey(family.SingularName);
            if (_declaredMutableUserReferenceFieldsByResource.TryGetValue(normSingular, out HashSet<string>? singular) && singular.Count > 0)
            {
                return singular;
            }

            return null;
        }

        public bool IsDeclaredSharedTenantResource(ResourceFamilyGroup family)
        {
            if (_sharedTenantResources.Count == 0)
            {
                return false;
            }

            return _sharedTenantResources.Contains(NormalizeResourceKey(family.ResourceFamily))
                || _sharedTenantResources.Contains(NormalizeResourceKey(family.SingularName));
        }

        public string? ResolveExplicitPersonaRoleId(SecurityPersonaDescriptor persona)
        {
            if (_personaRoleIds.TryGetValue(persona, out IReadOnlyList<string>? ids) && ids is { Count: > 0 })
            {
                foreach (string id in ids)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return id.Trim();
                    }
                }
            }

            return null;
        }

        private void MergeDeclaredImmutableFields(IEnumerable<KeyValuePair<string, IReadOnlySet<string>>> source)
        {
            foreach ((string key, IReadOnlySet<string> cols) in source)
            {
                if (string.IsNullOrWhiteSpace(key) || cols is null || cols.Count == 0)
                {
                    continue;
                }

                string normKey = NormalizeResourceKey(key);
                if (!_declaredImmutableFieldsByResource.TryGetValue(normKey, out HashSet<string>? merged))
                {
                    merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _declaredImmutableFieldsByResource[normKey] = merged;
                }

                foreach (string col in cols)
                {
                    if (!string.IsNullOrWhiteSpace(col))
                    {
                        merged.Add(col.Trim());
                    }
                }
            }
        }

        private void MergeDeclaredMutableUserReferenceFields(IEnumerable<KeyValuePair<string, IReadOnlySet<string>>> source)
        {
            foreach ((string key, IReadOnlySet<string> cols) in source)
            {
                if (string.IsNullOrWhiteSpace(key) || cols is null || cols.Count == 0)
                {
                    continue;
                }

                string normKey = NormalizeResourceKey(key);
                if (!_declaredMutableUserReferenceFieldsByResource.TryGetValue(normKey, out HashSet<string>? merged))
                {
                    merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _declaredMutableUserReferenceFieldsByResource[normKey] = merged;
                }

                foreach (string col in cols)
                {
                    if (!string.IsNullOrWhiteSpace(col))
                    {
                        merged.Add(col.Trim());
                    }
                }
            }
        }

        public Dictionary<string, string> OwnerBaselinePayloadOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, SecuritySuccessfulOwnerBaselineSample> SuccessfulOwnerBaselines { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public bool TryGetSuccessfulOwnerBaseline(
            string? endpointId,
            out SecuritySuccessfulOwnerBaselineSample? sample)
        {
            if (!string.IsNullOrWhiteSpace(endpointId)
                && SuccessfulOwnerBaselines.TryGetValue(endpointId, out SecuritySuccessfulOwnerBaselineSample? found))
            {
                sample = found;
                return true;
            }

            sample = null;
            return false;
        }

        public IReadOnlyDictionary<string, IReadOnlyList<string>> RawSeededResourceIds => _rawSeededResourceIds;

        public List<MSecurityFinding> Findings { get; } = [];

        public List<SecurityFlowTranscript> Transcripts { get; } = [];

        public List<SecurityOracleVerificationRecord> OracleVerifications { get; } = [];

        public int FlowChainsAttempted { get; private set; }

        public int FlowChainsCompleted { get; private set; }

        public int FlowChainsEvaluated { get; private set; }

        public bool HaltedByMemoryWatchdog { get; set; }

        public int ProbesExecuted => Volatile.Read(ref _probesExecuted);

        public void IncrementProbes() => Interlocked.Increment(ref _probesExecuted);

        public void RecordRawSeededResourceIds(string key, IReadOnlyList<string> ids)
        {
            _rawSeededResourceIds[key] = ids;
        }

        public void RecordBaseline403(SecurityPersonaDescriptor persona, string endpointId, string url)
        {
            _baseline403Keys.Add($"{persona}|{endpointId}");
            _ = url;
        }

        public void RemoveBaseline403(SecurityPersonaDescriptor persona, string endpointId)
        {
            _baseline403Keys.Remove($"{persona}|{endpointId}");
        }

        public void ClearBaseline403ForPersona(SecurityPersonaDescriptor persona)
        {
            string prefix = $"{persona}|";
            _baseline403Keys.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        public bool WasBaseline403(SecurityPersonaDescriptor persona, string endpointId)
            => _baseline403Keys.Contains($"{persona}|{endpointId}");

        public void RecordChainAttempt(string chainType)
        {
            MutableChainTypeStats stats = GetOrCreateStats(chainType);
            stats.Attempted++;
            stats.SkipReason = null;
            FlowChainsAttempted++;
        }

        public void RecordChainOutcome(
            string chainType,
            bool completed,
            string ruleId,
            SecurityPersonaDescriptor persona,
            string endpointId,
            string outcome,
            int statusCode,
            string reason,
            string details)
        {
            string effectiveOutcome = outcome;
            string effectiveReason = reason;
            string effectiveDetails = details;

            // W2 Hard Safety Net: Transient rejections (408/429/502/503/504/0) MUST NEVER be recorded as Pass.
            if (string.Equals(effectiveOutcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && FlowDataStateOracle.IsTransientRejectionStatus(statusCode))
            {
                effectiveOutcome = "NotEvaluated";
                effectiveReason = "TransientRejection";
                if (!effectiveDetails.Contains("ObservedStatus=", StringComparison.OrdinalIgnoreCase))
                {
                    effectiveDetails = string.IsNullOrWhiteSpace(effectiveDetails)
                        ? $"ObservedStatus={statusCode}"
                        : $"{effectiveDetails}; ObservedStatus={statusCode}";
                }
            }

            // Y6 + Z1: Never stamp Pass for a non-operational or capability-unproven attacker persona (do NOT mask real Fail!).
            if (IsAttackerPersona(persona) && !IsPersonaOperational(persona))
            {
                bool isPassOutcome = string.Equals(effectiveOutcome, "Pass", StringComparison.OrdinalIgnoreCase);
                bool isNotEvaluatedRejection = string.Equals(effectiveOutcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(effectiveReason, "OwnerControlFailed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(effectiveReason, "EndpointRejectedWithoutAuthEvidence", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(effectiveReason, "AttackRejectedWithoutOwnerControl", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(effectiveReason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase));

                if (isPassOutcome || isNotEvaluatedRejection)
                {
                    effectiveOutcome = "NotEvaluated";
                    effectiveReason = "AttackerPersonaNotOperational";
                    string diag = FormatPersonaOperationalDiagnostics(persona);
                    if (!effectiveDetails.Contains("PreflightReason=", StringComparison.OrdinalIgnoreCase))
                    {
                        effectiveDetails = string.IsNullOrWhiteSpace(effectiveDetails)
                            ? diag
                            : $"{effectiveDetails}; {diag}";
                    }
                }
            }
            else if (IsAttackerPersona(persona)
                && string.Equals(effectiveOutcome, "Pass", StringComparison.OrdinalIgnoreCase))
            {
                bool isC7 = string.Equals(chainType, "C7", StringComparison.OrdinalIgnoreCase);

                // Wave 29f (Rule 4): InsufficientPermissionOrRole NEVER emits an ownership Pass outside C7.
                if (!isC7 && persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                {
                    bool hasTenantCap = TryGetTenantScopedBusinessCapability(persona, out SecurityPersonaResourceCapabilityRecord? rolePolicyCap)
                        && rolePolicyCap is { IsCapable: true };
                    effectiveOutcome = "NotEvaluated";
                    effectiveReason = hasTenantCap ? "RoleDenied" : "AttackerCapabilityUnproven";
                    if (rolePolicyCap is not null && !effectiveDetails.Contains("ProbedEndpoint=", StringComparison.OrdinalIgnoreCase))
                    {
                        string capDiag = FormatCapabilityDiagnostics(rolePolicyCap);
                        effectiveDetails = string.IsNullOrWhiteSpace(effectiveDetails)
                            ? capDiag
                            : $"{effectiveDetails}; {capDiag}";
                    }
                }
                else
                {
                    SecurityPersonaResourceCapabilityRecord? unprovenCap = null;
                    if (isC7
                        && TryGetTenantScopedBusinessCapability(persona, out SecurityPersonaResourceCapabilityRecord? policyCap)
                        && policyCap is { IsCapable: false })
                    {
                        unprovenCap = policyCap;
                    }
                    else if (!isC7
                        && TryGetPersonaEndpointCapability(persona, endpointId, out SecurityPersonaResourceCapabilityRecord? epCap)
                        && epCap is { IsCapable: false })
                    {
                        unprovenCap = epCap;
                    }

                    if (unprovenCap is not null)
                    {
                        effectiveOutcome = "NotEvaluated";
                        effectiveReason = "AttackerCapabilityUnproven";
                        string capDiag = FormatCapabilityDiagnostics(unprovenCap);
                        if (!effectiveDetails.Contains("ProbedEndpoint=", StringComparison.OrdinalIgnoreCase))
                        {
                            effectiveDetails = string.IsNullOrWhiteSpace(effectiveDetails)
                                ? capDiag
                                : $"{effectiveDetails}; {capDiag}";
                        }
                    }
                }
            }

            bool isOwnershipChain = string.Equals(chainType, "C3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(chainType, "C8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(chainType, "TierA_RandomWalk", StringComparison.OrdinalIgnoreCase);
            if (isOwnershipChain
                && IsAttackerPersona(persona)
                && FlowGraph.Nodes.Any(n => string.Equals(n.Endpoint.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)))
            {
                RecordEndpointOwnershipOutcome(endpointId, persona, effectiveOutcome, effectiveReason);
            }

            MutableChainTypeStats stats = GetOrCreateStats(chainType);
            if (completed)
            {
                stats.Completed++;
                FlowChainsCompleted++;
            }

            if (string.Equals(effectiveOutcome, "Pass", StringComparison.OrdinalIgnoreCase))
            {
                stats.Evaluated++;
                stats.Pass++;
                FlowChainsEvaluated++;
            }
            else if (string.Equals(effectiveOutcome, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                stats.Evaluated++;
                stats.Fail++;
                FlowChainsEvaluated++;
            }
            else
            {
                stats.NotEvaluated++;
            }

            string normalizedDetails = EnsureInferenceSourceTag(effectiveDetails, SecurityFlowInferenceSources.ObservedRuntime);
            _oracleRecordChainTypes.Add(chainType);
            OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: ruleId,
                Persona: persona.ToString(),
                EndpointId: endpointId,
                Outcome: effectiveOutcome,
                StatusCode: statusCode,
                Reason: effectiveReason,
                Details: normalizedDetails));
        }

        public void RecordBudgetExhausted(
            string chainType,
            string ruleId,
            SecurityPersonaDescriptor persona,
            string endpointId,
            string details)
        {
            MutableChainTypeStats stats = GetOrCreateStats(chainType);
            stats.BudgetExhausted++;
            stats.NotEvaluated++;
            string normalizedDetails = EnsureInferenceSourceTag(details, SecurityFlowInferenceSources.ObservedRuntime);
            _oracleRecordChainTypes.Add(chainType);
            OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: ruleId,
                Persona: persona.ToString(),
                EndpointId: endpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "BudgetExhausted",
                Details: normalizedDetails));
        }

        public void SetSkipReasonIfUnused(string chainType, string skipReason)
        {
            MutableChainTypeStats stats = GetOrCreateStats(chainType);
            if (stats.Attempted == 0 && stats.BudgetExhausted == 0 && string.IsNullOrWhiteSpace(stats.SkipReason))
            {
                stats.SkipReason = skipReason;
            }
        }

        public IReadOnlyDictionary<string, FlowChainTypeStats> BuildChainTypeStatsSnapshot()
        {
            Dictionary<string, FlowChainTypeStats> snapshot = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, MutableChainTypeStats val) in _statsByType)
            {
                snapshot[key] = val.ToImmutable();
            }

            return snapshot;
        }

        public void ReleaseReservedC5Budget() => Volatile.Write(ref _c5BudgetReserved, 0);

        public bool HasBudget(int requiredRequests)
        {
            if (_stopwatch.Elapsed >= _timeBudget)
            {
                return false;
            }

            int effectiveLimit = Volatile.Read(ref _c5BudgetReserved) != 0
                ? _maxRequests - _reservedC5Requests
                : _maxRequests;
            return Volatile.Read(ref _probesExecuted) + requiredRequests <= effectiveLimit;
        }

        public void AddFindingIfUnique(string dedupKey, MSecurityFinding finding)
        {
            finding.Evidence = EnsureInferenceSourceTag(finding.Evidence, SecurityFlowInferenceSources.ObservedRuntime);
            if (finding.Severity > MSecuritySeverity.Medium
                && IsKeywordOnlyFindingWithoutDbOrRuntimeProof(finding.Evidence))
            {
                finding.Severity = MSecuritySeverity.Medium;
            }

            if (_emittedKeys.Add(dedupKey))
            {
                Findings.Add(finding);
            }
        }

        private static string EnsureInferenceSourceTag(string? text, string fallbackSource)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return $"InferenceSource={fallbackSource}";
            }

            if (text.Contains("InferenceSource=", StringComparison.OrdinalIgnoreCase))
            {
                return text;
            }

            return $"{text}; InferenceSource={fallbackSource}";
        }

        private static bool IsKeywordOnlyFindingWithoutDbOrRuntimeProof(string? evidence)
        {
            if (string.IsNullOrWhiteSpace(evidence)
                || !evidence.Contains("InferenceSource=Keyword", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Law 3 DB-confirmed escalation records CanObserveDb=True with real SQL/row writes;
            // any keyword-only finding without DB-proven persistence or declared requirement is capped at Medium.
            bool hasConfirmedDbLaw3 = evidence.Contains("Law=Law3", StringComparison.OrdinalIgnoreCase)
                && evidence.Contains("CanObserveDb=True", StringComparison.OrdinalIgnoreCase)
                && (evidence.Contains("RowCreated=True", StringComparison.OrdinalIgnoreCase)
                    || evidence.Contains("RowChanged=True", StringComparison.OrdinalIgnoreCase)
                    || (evidence.Contains("PeerSqlWrites=", StringComparison.OrdinalIgnoreCase)
                        && !evidence.Contains("PeerSqlWrites=0", StringComparison.OrdinalIgnoreCase)));

            return !hasConfirmedDbLaw3;
        }

        private MutableChainTypeStats GetOrCreateStats(string chainType)
        {
            if (!_statsByType.TryGetValue(chainType, out MutableChainTypeStats? stats))
            {
                stats = new MutableChainTypeStats(chainType);
                _statsByType[chainType] = stats;
            }

            return stats;
        }
    }

    private static bool ShouldHaltForMemoryWatchdog(long maxWorkingSetMb, SimulationExecutionState state)
    {
        if (maxWorkingSetMb <= 0)
        {
            return false;
        }

        long limitBytes = maxWorkingSetMb * 1024L * 1024L;
        long currentBytes = Process.GetCurrentProcess().WorkingSet64;
        if (currentBytes < limitBytes)
        {
            return false;
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        currentBytes = Process.GetCurrentProcess().WorkingSet64;
        if (currentBytes < limitBytes)
        {
            return false;
        }

        state.Logger.LogWarning(
            "[CombinatorialFlowMatrixRunner] MemoryWatchdog triggered: WorkingSet={WorkingSetMb} MB exceeded limit {LimitMb} MB after GC after {Chains} flow chains. Halting gracefully.",
            currentBytes / (1024L * 1024L),
            maxWorkingSetMb,
            state.FlowChainsCompleted);
        return true;
    }

    private static async Task WriteSimulationCheckpointAsync(
        string outputPath,
        SimulationExecutionState state,
        string status,
        CancellationToken cancellationToken)
    {
        try
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = new
            {
                Status = status,
                TimestampUtc = DateTimeOffset.UtcNow,
                Seed = $"0x{state.Seed:X16}",
                FlowChainsExecuted = state.FlowChainsCompleted,
                state.FlowChainsAttempted,
                state.FlowChainsCompleted,
                state.FlowChainsEvaluated,
                FlowChainsByType = state.BuildChainTypeStatsSnapshot(),
                state.ProbesExecuted,
                state.HaltedByMemoryWatchdog,
                FindingCount = state.Findings.Count,
                TranscriptCount = state.Transcripts.Count,
                OracleVerificationCount = state.OracleVerifications.Count,
                Findings = state.Findings,
                Transcripts = state.Transcripts
            };

            string json = JsonSerializer.Serialize(payload, CheckpointJsonOptions);
            string tempPath = fullPath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.Logger.LogWarning(
                ex,
                "[CombinatorialFlowMatrixRunner] Failed writing simulation checkpoint to '{OutputPath}': {Message}",
                outputPath,
                ex.Message);
        }
    }

    private static int GetOutboundHttpCount(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyCollection<Sandbox.SandboxOutboundHttpRequestRecord> records)
        {
            return records.Count;
        }

        return 0;
    }

    private sealed class ScopedEfSqlTaintListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _canaryToken;
        private readonly IDisposable _allListenersSub;
        private readonly List<IDisposable> _efSubs = [];
        private readonly object _sync = new();

        public ScopedEfSqlTaintListener(string canaryToken)
        {
            _canaryToken = canaryToken;
            _allListenersSub = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public string? MatchedCommandText { get; private set; }

        public void OnNext(DiagnosticListener value)
        {
            if (string.Equals(value.Name, "Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            {
                IDisposable sub = value.Subscribe(this);
                lock (_sync)
                {
                    _efSubs.Add(sub);
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (MatchedCommandText is not null
                || !value.Key.EndsWith(".CommandExecuting", StringComparison.Ordinal)
                || value.Value is null)
            {
                return;
            }

            PropertyInfo? commandProp = value.Value.GetType().GetProperty("Command", BindingFlags.Public | BindingFlags.Instance);
            if (commandProp?.GetValue(value.Value) is DbCommand cmd
                && !string.IsNullOrWhiteSpace(cmd.CommandText)
                && cmd.CommandText.Contains(_canaryToken, StringComparison.OrdinalIgnoreCase))
            {
                MatchedCommandText = cmd.CommandText;
            }
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }

        public void Dispose()
        {
            _allListenersSub.Dispose();
            lock (_sync)
            {
                foreach (IDisposable sub in _efSubs)
                {
                    sub.Dispose();
                }

                _efSubs.Clear();
            }
        }
    }
}
