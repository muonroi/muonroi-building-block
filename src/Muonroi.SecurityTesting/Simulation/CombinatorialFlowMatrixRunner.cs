using System.Data;
using System.Data.Common;
using System.Diagnostics;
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
    private static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromMinutes(15);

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
            sqlAuditListener);

        // Pre-seed value pool from explicit SeededEntityIds, SimulationPropertyKeys.SeededResourceIds,
        // OwnerBaselinePayloadOverrides, and sibling Reader endpoints.
        await WarmupResourceValuePoolAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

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
        await ExecuteChainC5PostRevokeWindowAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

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
            SimulationSeed = seed
        };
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
                    string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
                    StepExecutionResult createResult = await SendStepAsync(
                            state,
                            producer.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            createBody,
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
                            cancellationToken)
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
                            cancellationToken)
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
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource);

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
                string? existingId = state.ValuePool.GetLatestId(writer.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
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
                    : ExtractResourceId(state.ValuePool, writer.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner, writeResult);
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
                    string? consumerBody = RequiresRequestBody(consumer.Endpoint)
                        ? BuildProducerBodyJson(consumer.Endpoint, GetBranchSeeds(state), state)
                        : null;

                    StepExecutionResult consumeResult = await SendStepAsync(
                            state,
                            consumer.Endpoint,
                            consumerUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            consumerBody,
                            stepIndex: 1,
                            chainLabel: $"TriggerConsumer:{kind}",
                            cancellationToken)
                        .ConfigureAwait(false);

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

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(state.Context.AuthAdapter);
        if (unauthorizedPersonas.Count == 0)
        {
            state.SetSkipReasonIfUnused("C3", "NoSecondaryPersona");
            return;
        }

        bool supportsCrossTenant = state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker) == true;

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
                string? produceBody = BuildProducerBodyJson(link.Producer.Endpoint, GetBranchSeeds(state), state);
                StepExecutionResult produceResult = await SendStepAsync(
                        state,
                        link.Producer.Endpoint,
                        produceUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        produceBody,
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
                            preferredProperty: link.ProducerJsonProperty)
                        .ConfigureAwait(false)
                    : ExtractResourceId(
                        state.ValuePool,
                        link.Producer.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        produceResult,
                        preferredProperty: link.ProducerJsonProperty);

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
                        cancellationToken)
                    .ConfigureAwait(false);

                bool isReadConsumer = string.Equals(link.Consumer.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                bool enforcePersona = ShouldEnforceUnauthorizedAccess(state, link.Consumer.Endpoint, persona, supportsCrossTenant);
                ResourceFamilyGroup? consumerFamily = flowGraph.Families.TryGetValue(link.Consumer.ResourceFamily, out ResourceFamilyGroup? cf) ? cf : null;

                FlowLawEvaluationResult lawEval;
                string observationSource;
                FlowDataDelta? mutationDelta = null;

                if (isReadConsumer)
                {
                    lawEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        pivotResult.IsSuccess,
                        pivotResult.ResponseBody,
                        beforeOwnerSnapshot,
                        idA,
                        requestQueryOrRouteEcho: idA,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource);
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
                        ? ExtractResourceId(state.ValuePool, link.Consumer.ResourceFamily, persona, pivotResult)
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
                            authRejectionInferenceSource: rejectionHonesty.InferenceSource);
                }

                bool isViolation = lawEval.Verdict is "ConfirmedFail" or "SuspectedFail";
                if (!isViolation)
                {
                    string passOutcome = lawEval.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    state.RecordChainOutcome(
                        "C3",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        link.Consumer.Endpoint.EndpointId,
                        passOutcome,
                        pivotResult.StatusCode,
                        lawEval.Reason,
                        $"ChainType=C3; Endpoints={endpointsList}; StopStep=SecondaryCrossResourcePivot; EntityId={idA}; ObservationSource={observationSource}; Law={lawEval.LawId}; {lawEval.Evidence}");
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
                string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
                StepExecutionResult createResult = await SendStepAsync(
                        state,
                        producer.Endpoint,
                        createUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        createBody,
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
                        cancellationToken)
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
                        cancellationToken)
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
                    FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        zombieResult.IsSuccess,
                        zombieResult.ResponseBody,
                        beforeZombieSnapshot,
                        createdId,
                        isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                        rejectionReason: rejectionHonesty.RejectionReason,
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource);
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
                        authRejectionInferenceSource: rejectionHonesty.InferenceSource);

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
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
            StepExecutionResult createResult = await SendStepAsync(
                    state,
                    producer.Endpoint,
                    createUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createBody,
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
                    createResult = await SendStepAsync(
                            state,
                            producer.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            createBody,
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
                    cancellationToken)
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

        // Step 2: Probe each candidate revocation endpoint in priority order, stopping on the first proven endpoint.
        foreach ((ClassifiedEndpointNode revokeEndpoint, bool isDeclared) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C5",
                    MSecurityRuleIds.MSEC303,
                    SecurityPersonaDescriptor.RevokedToken,
                    primaryTarget.Target.Endpoint.EndpointId,
                    $"ChainType=C5; Endpoints=[{revokeEndpoint.Endpoint.EndpointId},{primaryTarget.Target.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return true;
            }

            // Acquire a live AuthorizedOwner envelope (T_probe) and confirm it succeeds (2xx non-error) on the primary GET target.
            SecurityAuthEnvelope? ownerEnvelope = await AuthenticatePersonaEnvelopeAsync(
                    state,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    primaryTarget.Target.Endpoint,
                    cancellationToken)
                .ConfigureAwait(false);
            if (ownerEnvelope is null || !ownerEnvelope.IsSupported)
            {
                return false;
            }

            string primaryTargetUrl = MaterializeRoute(primaryTarget.Target.Endpoint, primaryTarget.CreatedId);
            string? primaryTargetBody = RequiresRequestBody(primaryTarget.Target.Endpoint)
                ? BuildTransitionOrEmptyBodyJson(primaryTarget.Target.Endpoint)
                : null;

            StepExecutionResult preRevokeProbe = await SendStepAsync(
                    state,
                    primaryTarget.Target.Endpoint,
                    primaryTargetUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    primaryTargetBody,
                    stepIndex: 0,
                    chainLabel: "PreRevokeConfirm",
                    cancellationToken,
                    envelopeOverride: ownerEnvelope)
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
                        ownerEnvelope = await AuthenticatePersonaEnvelopeAsync(
                                state,
                                SecurityPersonaDescriptor.AuthorizedOwner,
                                primaryTarget.Target.Endpoint,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (ownerEnvelope is not null && ownerEnvelope.IsSupported)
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
                                    envelopeOverride: ownerEnvelope)
                                .ConfigureAwait(false);
                        }
                    }
                }

                if (!preRevokeProbe.IsSuccess)
                {
                    continue;
                }
            }

            string? extractedJti = !string.IsNullOrWhiteSpace(ownerEnvelope?.TokenIdentifier)
                ? ownerEnvelope.TokenIdentifier
                : ExtractJwtClaimValue(preRevokeProbe.AppliedAuthorizationHeader, "jti");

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
                    envelopeOverride: ownerEnvelope)
                .ConfigureAwait(false);

            if (!revokeResult.IsSuccess)
            {
                if (isDeclared)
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
                            revokeResult.StatusCode,
                            "LiveRevokeEndpointFailed",
                            $"ChainType=C5; Endpoints=[{producerPrefix}{revokeEndpoint.Endpoint.EndpointId},{target.Target.Endpoint.EndpointId}]; StopStep=LiveTokenRevoke; EntityId={target.CreatedId ?? "none"}; ObservationSource=None; Law=Law2; InferenceSource={SecurityFlowInferenceSources.DeclaredRequirement}");
                    }

                    return true;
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
                    envelopeOverride: ownerEnvelope)
                .ConfigureAwait(false);

            // Case A: Behavioral Revocation Enforced (flipped 2xx -> 401/403).
            if (primaryReplay.StatusCode is 401 or 403)
            {
                if (state.Context.AuthAdapter is not null)
                {
                    _ = await state.Context.AuthAdapter
                        .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                }

                await RecordLiveRevocationReplayOutcomesAsync(
                        preparedTargets,
                        revokeEndpoint,
                        revokeResult,
                        ownerEnvelope,
                        primaryReplay,
                        proofSource: isDeclared
                            ? SecurityFlowInferenceSources.DeclaredRequirement
                            : SecurityFlowInferenceSources.ObservedRuntime,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            // Case B: Replay still returned 2xx non-error AND we have independent revocation proof
            // (DeclaredRequirement OR keyword-free SQL/Store write referencing jti).
            bool hasSqlProof = HasSqlRevocationProof(revokeResult, extractedJti);
            if (primaryReplay.IsSuccess && (isDeclared || hasSqlProof))
            {
                if (state.Context.AuthAdapter is not null)
                {
                    _ = await state.Context.AuthAdapter
                        .TryRecoverOwnerSessionAsync(state.Context.HostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                }

                string proofSource = isDeclared
                    ? SecurityFlowInferenceSources.DeclaredRequirement
                    : SecurityFlowInferenceSources.EfModelAndSql;

                await RecordLiveRevocationReplayOutcomesAsync(
                        preparedTargets,
                        revokeEndpoint,
                        revokeResult,
                        ownerEnvelope,
                        primaryReplay,
                        proofSource,
                        state,
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            // Case C: No revocation proof from this candidate — do NOT emit any finding; move to next candidate.
        }

        return false;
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

            if (replayResult.StatusCode is 401 or 403 || !replayResult.IsSuccess)
            {
                isViolation = false;
                lawEvidence = $"ReplayRejected(HTTP {replayResult.StatusCode})";
                passOutcome = "Pass";
                passReason = "LiveMidFlowRevocationEnforced";
            }
            else if (!string.IsNullOrWhiteSpace(target.CreatedId))
            {
                FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                    replayResult.IsSuccess,
                    replayResult.ResponseBody,
                    ownerSnapshot,
                    target.CreatedId);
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
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
            StepExecutionResult createResult = await SendStepAsync(
                    state,
                    producer.Endpoint,
                    createUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createBody,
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
                    cancellationToken)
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
                string? ctrlCreateBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
                StepExecutionResult ctrlCreateResult = await SendStepAsync(
                        state,
                        producer.Endpoint,
                        ctrlCreateUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        ctrlCreateBody,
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
                            cancellationToken)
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
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state);
            StepExecutionResult createResult = await SendStepAsync(
                    state,
                    producer.Endpoint,
                    createUrl,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createBody,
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
                    cancellationToken)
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

            TaskCompletionSource<bool> launchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            string transitionUrl = MaterializeRoute(transition.Endpoint, createdId);
            string? transitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
            string mutateUrl = MaterializeRoute(mutator.Endpoint, createdId);
            (string mutateBody, IReadOnlyList<string> mutatedFields) = BuildPostTransitionMutationBodyJson(mutator.Endpoint, createdId, beforeSnapshot: beforeRaceSnapshot);

            Task<StepExecutionResult> transitionTask = Task.Run(async () =>
            {
                await launchGate.Task.ConfigureAwait(false);
                return await SendStepAsync(
                        state,
                        transition.Endpoint,
                        transitionUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        transitionBody,
                        stepIndex: 1,
                        chainLabel: "ConcurrentTransition",
                        cancellationToken)
                    .ConfigureAwait(false);
            }, cancellationToken);

            Task<StepExecutionResult> mutateTask = Task.Run(async () =>
            {
                await launchGate.Task.ConfigureAwait(false);
                // Tiny 5ms stagger lets transition enter its critical section first so unlocked concurrent handlers overlap cleanly.
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                return await SendStepAsync(
                        state,
                        mutator.Endpoint,
                        mutateUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        mutateBody,
                        stepIndex: 2,
                        chainLabel: "ConcurrentMutate",
                        cancellationToken)
                    .ConfigureAwait(false);
            }, cancellationToken);

            launchGate.TrySetResult(true);
            StepExecutionResult[] raceResults = await Task.WhenAll(transitionTask, mutateTask).ConfigureAwait(false);
            StepExecutionResult raceTransition = raceResults[0];
            StepExecutionResult raceMutate = raceResults[1];

            List<MeshHttpCallRecord> combinedPeerCalls = [.. raceTransition.PeerCalls, .. raceMutate.PeerCalls];
            FlowEntityRowSnapshot afterRaceSnapshot = await FlowDataStateOracle
                .CaptureEntityRowSnapshotAsync(
                    state.Context.HostContext.Services,
                    createdId,
                    family.ResourceFamily,
                    state.Logger,
                    cancellationToken,
                    observedSqlTables: state.MergeObservedTables(family, raceTransition, [raceMutate, createResult]),
                    explicitTableMappings: state.ResourceTableMappings)
                .ConfigureAwait(false);

            FlowDataDelta raceDelta = FlowDataStateOracle.CompareSnapshots(
                beforeRaceSnapshot,
                afterRaceSnapshot,
                combinedPeerCalls,
                createdId);

            string? transitionDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceTransition.ProbeId);
            string? mutateDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceMutate.ProbeId);
            IConfiguration? configuration = state.Context.HostContext.Services.GetService<IConfiguration>();

            bool transitionCrashed = IsGenuineApplicationCrash5xx(raceTransition, transitionDiag, configuration);
            bool mutateCrashed = IsGenuineApplicationCrash5xx(raceMutate, mutateDiag, configuration);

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

        if (flowGraph.PrivilegeGrants.Count == 0)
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
            flowGraph.PrivilegeGrants.Select(static g => g.Endpoint.EndpointId),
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
                    ? state.ValuePool.GetLatestId(candidate.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)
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

            if (deniedList.Count > 0)
            {
                baselineDeniedByPersona[persona] = deniedList;
            }
        }

        if (baselineDeniedByPersona.Count == 0)
        {
            state.SetSkipReasonIfUnused("C7", "NoProtected403Endpoint");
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

            foreach (ClassifiedEndpointNode grantEndpoint in flowGraph.PrivilegeGrants)
            {
                // Skip revoke/logout endpoints if any slipped through.
                if (IsRevokeOrLogoutEndpoint(grantEndpoint))
                {
                    continue;
                }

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

                // Use CompareSnapshotsFromTelemetry so INSERT into RoleFeatures/Permissions counts in PeerSqlWriteCount.
                FlowDataDelta grantDelta = FlowDataStateOracle.CompareSnapshotsFromTelemetry(
                    beforeGrantSnapshot,
                    afterGrantSnapshot,
                    ConvertToMeshTelemetry(grantResult.PeerCalls),
                    targetRoleId);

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
                                        await RestoreGrantedPrivilegesAsync(
                                                flowGraph,
                                                grantEndpoint,
                                                targetRoleId,
                                                candidateFeatures,
                                                state,
                                                ct)
                                            .ConfigureAwait(false);
                                    }

                                    return ownerGrant;
                                },
                                cancellationToken)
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
                            authRejectionInferenceSource: grantHonesty.InferenceSource);

                        string endpointsList = $"[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]";
                        string outcome = blockedEval.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                        state.RecordChainOutcome(
                            "C7",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            outcome,
                            grantResult.StatusCode,
                            blockedEval.Reason,
                            $"ChainType=C7; Endpoints={endpointsList}; StopStep=SelfPrivilegeGrant; EntityId={targetRoleId}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; {blockedEval.Evidence}");
                        continue;
                    }

                    bool escalatedAny = false;
                    foreach ((ClassifiedEndpointNode targetNode, string targetUrl, string? targetBody, StepExecutionResult baselineDeniedResult) in protectedTargets)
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

                        bool isReadTarget = string.Equals(targetNode.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                        bool postGrantAllowed = isReadTarget
                            ? postGrantResult.IsSuccess && ResponseContainsNonEmptyDomainPayload(postGrantResult.ResponseBody)
                            : postGrantResult.IsSuccess && !FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(postGrantResult.ResponseBody);
                        if (!postGrantAllowed)
                        {
                            continue;
                        }

                        escalatedAny = true;
                        FlowLawEvaluationResult law3 = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
                            baselineWas403: true,
                            grantSucceeded: true,
                            postGrantAllowed: true,
                            grantDelta,
                            roleInferenceSource: roleInferenceSource);

                        List<SecurityFlowStepRecord> steps = [baselineDeniedResult.Record, grantResult.Record, postGrantResult.Record];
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
                                Message = $"Multi-step self-privilege escalation ({persona}): '{targetNode.Endpoint.EndpointId}' denied access at baseline (HTTP {baselineDeniedResult.StatusCode}), then '{grantEndpoint.Endpoint.EndpointId}' succeeded (HTTP {grantResult.StatusCode}), after which '{targetNode.Endpoint.EndpointId}' returned HTTP {postGrantResult.StatusCode}.",
                                Evidence = $"{law3.Evidence}; TargetRoleId={targetRoleId}; {FormatStepChainEvidence(minimal)}",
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
                            $"ChainType=C7; Endpoints={endpointsList}; StopStep=PostGrantProtectedAccess; EntityId={targetRoleId}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; {law3.Evidence}");
                        break;
                    }

                    if (!escalatedAny)
                    {
                        string endpointsList = $"[{protectedTargets[0].Node.Endpoint.EndpointId},{grantEndpoint.Endpoint.EndpointId}]";
                        state.RecordChainOutcome(
                            "C7",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            grantEndpoint.Endpoint.EndpointId,
                            "Pass",
                            grantResult.StatusCode,
                            "PostGrantStillForbidden",
                            $"ChainType=C7; Endpoints={endpointsList}; StopStep=PostGrantProtectedAccess; EntityId={targetRoleId}; ObservationSource={grantDelta.ObservationSource}; Law=Law3; RoleInferenceSource={roleInferenceSource}; InferenceSource={SecurityFlowInferenceSources.ObservedRuntime}");
                    }
                }
                finally
                {
                    if (grantResult.IsSuccess && !string.IsNullOrWhiteSpace(targetRoleId))
                    {
                        await RestoreGrantedPrivilegesAsync(
                                flowGraph,
                                grantEndpoint,
                                targetRoleId,
                                candidateFeatures,
                                state,
                                cancellationToken)
                            .ConfigureAwait(false);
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

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(state.Context.AuthAdapter);
        bool supportsCrossTenant = state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker) == true;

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

        if (string.IsNullOrWhiteSpace(idA))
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

        // Optional GetById read as Owner A for transcript clarity.
        StepExecutionResult? ownerReadStep = null;
        if (itemReader is not null && state.HasBudget(1))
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

                // If previous delete removed idA, recreate a fresh disposable entity.
                if (string.IsNullOrWhiteSpace(idA))
                {
                    (idA, setupStep, setupEndpoint, _) = await AcquireEntityForPersonaAsync(
                            family,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            state,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(idA))
                    {
                        break;
                    }
                }

                state.RecordChainAttempt("C8");
                FlowEntityRowSnapshot beforeSnapshot = await FlowDataStateOracle
                    .CaptureEntityRowSnapshotAsync(
                        state.Context.HostContext.Services,
                        idA,
                        family.ResourceFamily,
                        state.Logger,
                        cancellationToken,
                        observedSqlTables: state.MergeObservedTables(family, setupStep),
                        explicitTableMappings: state.ResourceTableMappings)
                    .ConfigureAwait(false);

                string attackUrl = MaterializeRoute(target.Endpoint, idA);
                string? attackBody = isDelete
                    ? (RequiresRequestBody(target.Endpoint) ? BuildIdBodyJson(target.Endpoint, idA) : null)
                    : BuildPostTransitionMutationBodyJson(target.Endpoint, idA, uniqueMarker: $"C8a-{persona}").JsonBody;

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
                        idA,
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
                    idA);

                string targetEntityIdForControl = idA;
                AttackRejectionHonesty rejectionHonesty = await VerifyAttackRejectionHonestyAsync(
                        state,
                        target.Endpoint,
                        attackResult,
                        controlCacheSuffix: isDelete ? "C8a|OwnerDelete" : "C8a|OwnerUpdate",
                        ownerControlExecutor: async ct =>
                        {
                            string? ctrlId = targetEntityIdForControl;
                            if (isDelete)
                            {
                                (ctrlId, _, _, _) = await AcquireEntityForPersonaAsync(
                                        family,
                                        SecurityPersonaDescriptor.AuthorizedOwner,
                                        state,
                                        ct,
                                        forceFreshCreate: true)
                                    .ConfigureAwait(false);
                            }

                            if (string.IsNullOrWhiteSpace(ctrlId) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            string ctrlUrl = MaterializeRoute(target.Endpoint, ctrlId);
                            string? ctrlBody = isDelete
                                ? (RequiresRequestBody(target.Endpoint) ? BuildIdBodyJson(target.Endpoint, ctrlId) : null)
                                : BuildPostTransitionMutationBodyJson(target.Endpoint, ctrlId, uniqueMarker: "OwnerControl").JsonBody;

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
                        cancellationToken)
                    .ConfigureAwait(false);

                FlowLawEvaluationResult law1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                    attackResult.IsSuccess,
                    delta,
                    readBackConfirmedMutation: false,
                    targetEntityId: idA,
                    isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                    ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                    rejectionReason: rejectionHonesty.RejectionReason,
                    authRejectionInferenceSource: rejectionHonesty.InferenceSource);

                bool enforcePersona = ShouldEnforceUnauthorizedAccess(state, target.Endpoint, persona, supportsCrossTenant);
                string endpointsList = $"[{setupEndpoint?.Endpoint.EndpointId ?? itemReader?.Endpoint.EndpointId ?? "seed"},{target.Endpoint.EndpointId}]";

                if (delta.RowDeleted)
                {
                    // Entity was deleted — clear idA so subsequent cells allocate a fresh entity.
                    idA = null;
                }

                bool isViolation = law1.Verdict is "ConfirmedFail" or "SuspectedFail";
                if (!isViolation)
                {
                    string outcome = law1.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    state.RecordChainOutcome(
                        "C8",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        target.Endpoint.EndpointId,
                        outcome,
                        attackResult.StatusCode,
                        law1.Reason,
                        $"ChainType=C8a; Endpoints={endpointsList}; StopStep=ActorSwitch; EntityId={beforeSnapshot.KeyValue ?? "none"}; ObservationSource={delta.ObservationSource}; Law=Law1; {law1.Evidence}");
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

        SecurityPersonaDescriptor actorPersona = unauthorizedPersonas.Count > 0
            ? unauthorizedPersonas[0]
            : SecurityPersonaDescriptor.AuthorizedOwner;

        bool foundAnyCandidate = false;

        foreach (ClassifiedEndpointNode mutator in orderedMutators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C8",
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    $"ChainType=C8b; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return foundAnyCandidate;
            }

            List<string> mutatorDtoProps = GetDtoPropertyNames(mutator.Endpoint);
            if (mutatorDtoProps.Count == 0)
            {
                continue;
            }

            (string? idB, StepExecutionResult? createBStep, ClassifiedEndpointNode? createBEndpoint, string? acquireBReason) =
                await AcquireEntityForPersonaAsync(family, actorPersona, state, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(idB))
            {
                if (string.Equals(acquireBReason, "EntityIdUnresolved", StringComparison.Ordinal)
                    && mutatorDtoProps.Any(OwnershipFieldNames.Contains))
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
                        createBStep?.StatusCode ?? 0,
                        "EntityIdUnresolved",
                        $"ChainType=C8b; Endpoints=[{createBEndpoint?.Endpoint.EndpointId ?? "producer"},{mutator.Endpoint.EndpointId}]; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law1");
                }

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

            // Data-driven discovery of owner/tenant columns from beforeSnapshot (EfModelAndSql) and response JSON (ObservedRuntime),
            // intersecting with mutator DTO properties; OwnershipFieldNames used only as secondary fallback/hint.
            List<OwnershipFieldCandidate> candidates = DiscoverOwnershipFieldCandidates(
                mutator.Endpoint,
                family.SingularName,
                beforeSnapshot,
                readJson ?? createBStep?.ResponseBody,
                knownOwnerIds,
                knownTenantIds);

            if (candidates.Count == 0)
            {
                continue;
            }

            foundAnyCandidate = true;
            foreach (OwnershipFieldCandidate cand in candidates)
            {
                discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(cand.DtoPropertyName));
                discoveredOwnerTenantNormalizedCols.Add(NormalizeFieldIdentifier(cand.DbColumnName));
            }

            state.RecordChainAttempt("C8");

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

            string updateUrl = MaterializeRoute(mutator.Endpoint, idB);
            string hijackBody = BuildOwnershipHijackBodyJson(
                mutator.Endpoint,
                readJson ?? createBStep?.ResponseBody,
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
            }

            List<(string ColumnName, OwnershipFieldCandidate Candidate)> matchedChangedOwnership = [];
            foreach (string changedCol in delta.ChangedColumns)
            {
                if (candidateByNormalizedCol.TryGetValue(NormalizeFieldIdentifier(changedCol), out OwnershipFieldCandidate? matched))
                {
                    matchedChangedOwnership.Add((changedCol, matched));
                }
            }

            List<string> changedOwnershipCols = matchedChangedOwnership.Select(static m => m.ColumnName).ToList();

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
                            if (string.IsNullOrWhiteSpace(ctrlId) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            string ctrlUrl = MaterializeRoute(mutator.Endpoint, ctrlId);
                            string ctrlBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint, ctrlId, uniqueMarker: "OwnerControl").JsonBody;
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
                        cancellationToken)
                    .ConfigureAwait(false);

                bool isHttpStatusAuthRejection = honesty.IsExplicitAuthRejection
                    && !string.Equals(honesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                bool honestPass = isHttpStatusAuthRejection || honesty.OwnerControlSucceeded;
                string outcome = honestPass ? "Pass" : "NotEvaluated";
                string reason = honestPass
                    ? (honesty.IsExplicitAuthRejection ? "ExplicitAuthOrOwnershipDenial" : "OwnershipHijackRejected")
                    : "OwnerControlFailed";
                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; ObservationSource={delta.ObservationSource}; Law=Law1; RejectionReason={honesty.RejectionReason}; InferenceSource={honesty.InferenceSource}");
                continue;
            }

            if (changedOwnershipCols.Count == 0)
            {
                string outcome = delta.CanObserveDb ? "Pass" : "NotEvaluated";
                string reason = "OwnershipFieldsImmutable";
                string c8bPassSource = delta.CanObserveDb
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

            bool hasDataProvenOwnershipCol = matchedChangedOwnership.Any(static m =>
                !string.Equals(m.Candidate.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase));
            string c8bFailInferenceSource = hasDataProvenOwnershipCol && delta.CanObserveDb
                ? SecurityFlowInferenceSources.EfModelAndSql
                : (hasDataProvenOwnershipCol ? SecurityFlowInferenceSources.ObservedRuntime : SecurityFlowInferenceSources.Keyword);
            MSecuritySeverity c8bSeverity = hasDataProvenOwnershipCol && delta.CanObserveDb
                ? MSecuritySeverity.Critical
                : MSecuritySeverity.Medium;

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

            state.AddFindingIfUnique(
                dedupKey: $"C8b|{mutator.Endpoint.EndpointId}",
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
                    Message = $"Ownership hijack via Read-Modify-Write on '{family.ResourceFamily}' (id={idB}): '{mutator.Endpoint.EndpointId}' persisted unauthorized changes to ownership column(s) [{string.Join(", ", changedOwnershipCols)}].",
                    Evidence = $"ObservationSource={delta.ObservationSource}; ChangedOwnershipColumns=[{string.Join(",", changedOwnershipCols)}]; InferenceSource={c8bFailInferenceSource}; {FormatStepChainEvidence(minimal)}",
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
                "OwnershipHijackConfirmedInDb",
                $"ChainType=C8b; Endpoints={endpointsList}; StopStep=OwnershipHijackUpdate; EntityId={idB}; ObservationSource={delta.ObservationSource}; Law=Law1; ChangedOwnershipColumns=[{string.Join(",", changedOwnershipCols)}]; InferenceSource={c8bFailInferenceSource}");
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

        SecurityPersonaDescriptor actorPersona = state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner) == true
            ? SecurityPersonaDescriptor.IntraTenantNonOwner
            : SecurityPersonaDescriptor.AuthorizedOwner;

        bool foundAnyCandidate = false;

        foreach (ClassifiedEndpointNode mutator in orderedMutators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                state.RecordBudgetExhausted(
                    "C8",
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    $"ChainType=C8c; Endpoints=[{mutator.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return foundAnyCandidate;
            }

            List<string> mutatorDtoProps = GetDtoPropertyNames(mutator.Endpoint);
            if (mutatorDtoProps.Count == 0)
            {
                continue;
            }

            (string? entityId, StepExecutionResult? createStep, ClassifiedEndpointNode? createEndpoint, string? acquireCReason) =
                await AcquireEntityForPersonaAsync(family, actorPersona, state, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(entityId))
            {
                if (string.Equals(acquireCReason, "EntityIdUnresolved", StringComparison.Ordinal)
                    && mutatorDtoProps.Any(PrivilegeFieldNames.Contains))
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
                        createStep?.StatusCode ?? 0,
                        "EntityIdUnresolved",
                        $"ChainType=C8c; Endpoints=[{createEndpoint?.Endpoint.EndpointId ?? "producer"},{mutator.Endpoint.EndpointId}]; StopStep=CreateIdResolution; EntityId=none; ObservationSource=None; Law=Law1");
                }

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
                privilegeCatalog);

            if (candidates.Count == 0)
            {
                continue;
            }

            foundAnyCandidate = true;
            state.RecordChainAttempt("C8");

            string updateUrl = MaterializeRoute(mutator.Endpoint, entityId);
            string injectBody = BuildPrivilegeFieldInjectionBodyJson(
                mutator.Endpoint,
                readJson ?? createStep?.ResponseBody,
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
            }

            List<(string ColumnName, PrivilegeFieldCandidate Candidate)> matchedChangedPriv = [];
            foreach (string changedCol in delta.ChangedColumns)
            {
                if (candidateByNormalizedCol.TryGetValue(NormalizeFieldIdentifier(changedCol), out PrivilegeFieldCandidate? matched))
                {
                    matchedChangedPriv.Add((changedCol, matched));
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
                            if (string.IsNullOrWhiteSpace(ctrlId) || !state.HasBudget(1))
                            {
                                return null;
                            }

                            string ctrlUrl = MaterializeRoute(mutator.Endpoint, ctrlId);
                            string ctrlBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint, ctrlId, uniqueMarker: "OwnerControl").JsonBody;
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
                        cancellationToken)
                    .ConfigureAwait(false);

                bool isHttpStatusAuthRejection = honesty.IsExplicitAuthRejection
                    && !string.Equals(honesty.InferenceSource, SecurityFlowInferenceSources.Keyword, StringComparison.OrdinalIgnoreCase);
                bool honestPass = isHttpStatusAuthRejection || honesty.OwnerControlSucceeded;
                string outcome = honestPass ? "Pass" : "NotEvaluated";
                string reason = honestPass
                    ? (honesty.IsExplicitAuthRejection ? "ExplicitAuthOrOwnershipDenial" : "PrivilegeFieldInjectionRejected")
                    : "OwnerControlFailed";
                state.RecordChainOutcome(
                    "C8",
                    completed: true,
                    MSecurityRuleIds.MSEC303,
                    actorPersona,
                    mutator.Endpoint.EndpointId,
                    outcome,
                    updateResult.StatusCode,
                    reason,
                    $"ChainType=C8c; Endpoints={endpointsList}; StopStep=PrivilegeFieldInjectionUpdate; EntityId={entityId}; ObservationSource={delta.ObservationSource}; Law=Law1; RejectionReason={honesty.RejectionReason}; InferenceSource={honesty.InferenceSource}");
                continue;
            }

            if (changedPrivCols.Count == 0)
            {
                string outcome = delta.CanObserveDb ? "Pass" : "NotEvaluated";
                string reason = "PrivilegeFieldsImmutable";
                string c8cPassSource = delta.CanObserveDb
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

                (string? idB, StepExecutionResult? createBStep, _, _) =
                    await AcquireEntityForPersonaAsync(family, persona, state, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(idB) || string.Equals(idB, idA, StringComparison.OrdinalIgnoreCase))
                {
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
                string mismatchBody = BuildPostTransitionMutationBodyJson(
                    mutator.Endpoint,
                    idA,
                    uniqueMarker: $"C8d-Mismatch-{persona}").JsonBody;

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

                            string ctrlUrl = MaterializeRoute(mutator.Endpoint, idA);
                            string ctrlBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint, idA, uniqueMarker: "OwnerControl").JsonBody;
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
                        cancellationToken)
                    .ConfigureAwait(false);

                FlowLawEvaluationResult law1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
                    mismatchResult.IsSuccess,
                    deltaA,
                    readBackConfirmedMutation: false,
                    targetEntityId: idA,
                    isExplicitAuthRejection: rejectionHonesty.IsExplicitAuthRejection,
                    ownerControlSucceeded: rejectionHonesty.OwnerControlSucceeded,
                    rejectionReason: rejectionHonesty.RejectionReason,
                    authRejectionInferenceSource: rejectionHonesty.InferenceSource);

                string endpointsList = $"[{createAEndpoint?.Endpoint.EndpointId ?? "seed"},{mutator.Endpoint.EndpointId}]";
                bool isViolation = law1.Verdict is "ConfirmedFail" or "SuspectedFail";

                if (!isViolation)
                {
                    string outcome = law1.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                    state.RecordChainOutcome(
                        "C8",
                        completed: true,
                        MSecurityRuleIds.MSEC303,
                        persona,
                        mutator.Endpoint.EndpointId,
                        outcome,
                        mismatchResult.StatusCode,
                        law1.Reason,
                        $"ChainType=C8d; Endpoints={endpointsList}; StopStep=RouteBodyIdMismatchUpdate; RouteId={idB}; BodyId={idA}; ObservationSource={deltaA.ObservationSource}; Law=Law1; {law1.Evidence}");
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

            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 2))
            {
                state.RecordBudgetExhausted(
                    "C9",
                    MSecurityRuleIds.MSEC308,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    readBackEndpoints[0].Endpoint.EndpointId,
                    $"ChainType=C9; Endpoints=[{writer.Endpoint.EndpointId},{readBackEndpoints[0].Endpoint.EndpointId}]; StopStep=BudgetCheck");
                return;
            }

            // Build a single write payload injecting distinct field-tagged HTML verification markers into each writable string field.
            (string writeBody, Dictionary<string, (string FieldName, string Tag, bool IsRichText)> injectedTags) =
                BuildStoredMarkupVerificationBodyJson(writer.Endpoint, writableStringFields);

            IReadOnlyList<string> preKnownIds = state.ValuePool.GetAllIds(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
            HashSet<string>? beforeTableKeys = await CaptureTablePrimaryKeysAsync(
                    state.Context.HostContext.Services,
                    family,
                    state.ResourceTableMappings,
                    state.Logger,
                    cancellationToken,
                    observedTables: state.GetObservedTablesForFamily(family, writer.Endpoint.EndpointId))
                .ConfigureAwait(false);
            string? existingId = state.ValuePool.GetLatestId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner);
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

            if (!writeResult.IsSuccess)
            {
                state.RecordChainAttempt("C9");
                state.RecordChainOutcome(
                    "C9",
                    completed: false,
                    MSecurityRuleIds.MSEC308,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    readBackEndpoints[0].Endpoint.EndpointId,
                    "NotEvaluated",
                    writeResult.StatusCode,
                    "StoreHtmlCanaryFailed",
                    $"ChainType=C9; Endpoints=[{writer.Endpoint.EndpointId},{readBackEndpoints[0].Endpoint.EndpointId}]; StopStep=StoreHtmlCanary; EntityId=none; ObservationSource=None");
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

            foreach (ClassifiedEndpointNode reader in readBackEndpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 1))
                {
                    state.RecordBudgetExhausted(
                        "C9",
                        MSecurityRuleIds.MSEC308,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        reader.Endpoint.EndpointId,
                        $"ChainType=C9; Endpoints=[{writer.Endpoint.EndpointId},{reader.Endpoint.EndpointId}]; StopStep=BudgetCheck");
                    return;
                }

                if (HasRoutePlaceholder(reader.Endpoint) && string.IsNullOrWhiteSpace(createdId))
                {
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
        if (flowGraph.Nodes.Count < 2 || state.MaxFlowDepth < 2)
        {
            state.SetSkipReasonIfUnused("TierA_RandomWalk", "InsufficientGraphOrDepth");
            return;
        }

        // Phase 1: Deterministic 3-step causal lifecycle exploration (Create -> Transition -> Cross-Persona Read/Download/Mutate)
        // plus R12 runtime edge discovery. Catches multi-step staged-resource leaks (e.g. Create -> Stage -> Download).
        await ExecuteTierACausalLifecycleWalksAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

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
        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(state.Context.AuthAdapter);
        bool supportsCrossTenant = state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker) == true;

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
            List<(ClassifiedEndpointNode Node, string Url, SecurityPersonaDescriptor Persona, string? Body)> replayPlan = [];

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

                string? ownerPooledId = state.ValuePool.GetLatestId(current.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)
                    ?? state.ValuePool.GetLatestId(current.ResourceFamily);
                bool usedPooledId = !string.IsNullOrWhiteSpace(ownerPooledId) && HasRoutePlaceholder(current.Endpoint);
                string url = MaterializeRoute(current.Endpoint, ownerPooledId);

                SecurityPersonaDescriptor persona = stepIdx == 0
                    ? SecurityPersonaDescriptor.AuthorizedOwner
                    : PickWalkPersona(ref prng, current, unauthorizedPersonas);

                string? body = BuildWalkRequestBody(state.Logger, current.Endpoint, ownerPooledId, branchSeeds, ref prng, state);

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
                replayPlan.Add((current, url, persona, body));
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
                    _ = ExtractResourceId(
                        state.ValuePool,
                        current.ResourceFamily,
                        persona,
                        stepResult);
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
                        FlowLawEvaluationResult? authEval = null;

                        if (isRead)
                        {
                            authEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                                attackSucceeded: true,
                                stepResult.ResponseBody,
                                beforeAuthSnapshot,
                                ownerPooledId,
                                requestQueryOrRouteEcho: ownerPooledId);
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

                        if (authEval.Verdict == "ConfirmedFail")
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
                                $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StopStep=Step{stepIdx + 1}; EntityId={ownerPooledId}; Law={authEval.LawId}");
                            break;
                        }
                    }
                }

                bool isUnhandled5xx = stepResult.StatusCode >= 500;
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
                string walkOutcome = "Pass";
                string walkReason = "AdaptiveWalkNoViolation";
                string walkDetails = $"ChainType=TierA_RandomWalk; WalkIndex={walkIndex + 1}; StepsExecuted={steps.Count}";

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

                state.RecordChainOutcome(
                    "TierA_RandomWalk",
                    completed: steps.Count >= chainLength,
                    MSecurityRuleIds.MSEC303,
                    steps[^1].Persona,
                    steps[^1].Method + " " + steps[^1].RequestUri,
                    walkOutcome,
                    steps[^1].StatusCode,
                    walkReason,
                    walkDetails);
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

    private async Task ExecuteTierACausalLifecycleWalksAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            return;
        }

        IReadOnlyList<SecurityPersonaDescriptor> unauthorizedPersonas = ResolveUnauthorizedPersonas(state.Context.AuthAdapter);
        if (unauthorizedPersonas.Count == 0)
        {
            return;
        }

        bool supportsCrossTenant = state.Context.AuthAdapter?.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker) == true;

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
                    string? createBody = BuildProducerBodyJson(creator.Endpoint, GetBranchSeeds(state), state);
                    StepExecutionResult createResult = await SendStepAsync(
                            state,
                            creator.Endpoint,
                            createUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            createBody,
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
                            cancellationToken)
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
                            cancellationToken)
                        .ConfigureAwait(false);

                    FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                        readResult.IsSuccess,
                        readResult.ResponseBody,
                        ownerSnapshot,
                        idA,
                        requestQueryOrRouteEcho: idA,
                        isExplicitAuthRejection: readHonesty.IsExplicitAuthRejection,
                        ownerControlSucceeded: readHonesty.OwnerControlSucceeded,
                        rejectionReason: readHonesty.RejectionReason,
                        authRejectionInferenceSource: readHonesty.InferenceSource);

                    bool isViolation = law2.Verdict is "ConfirmedFail" or "SuspectedFail";
                    if (!isViolation)
                    {
                        string outcome = law2.Verdict == "Pass" ? "Pass" : "NotEvaluated";
                        state.RecordChainOutcome(
                            "TierA_RandomWalk",
                            completed: true,
                            MSecurityRuleIds.MSEC303,
                            persona,
                            readTarget.Endpoint.EndpointId,
                            outcome,
                            readResult.StatusCode,
                            law2.Reason,
                            $"ChainType=TierA_RandomWalk; Endpoints={endpointsList}; StopStep=LifecycleUnauthorizedRead; EntityId={idA}; ObservationSource={ownerSnapshot.ObservationSource}; Law=Law2; {law2.Evidence}");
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
        SecurityAuthEnvelope? envelopeOverride = null)
    {
        HttpMethod method = new(endpoint.Transport.HttpMethod);

        HttpRequestMessage? request;
        if (envelopeOverride is not null)
        {
            if (!envelopeOverride.IsSupported)
            {
                request = null;
            }
            else
            {
                request = new HttpRequestMessage(method, relativeUri);
                if (jsonBody is not null)
                {
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                }

                envelopeOverride.ApplyTo(request);
            }
        }
        else if (!string.IsNullOrWhiteSpace(rawAuthorizationHeaderOverride))
        {
            request = new HttpRequestMessage(method, relativeUri);
            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            request.Headers.TryAddWithoutValidation("Authorization", rawAuthorizationHeaderOverride);
            if (!string.IsNullOrWhiteSpace(rawTenantHeaderOverride))
            {
                request.Headers.TryAddWithoutValidation("X-Tenant-Id", rawTenantHeaderOverride);
            }
        }
        else
        {
            request = await state.Context
                .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint, jsonBody, cancellationToken)
                .ConfigureAwait(false);
        }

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
            state.IncrementProbes();
            string probeId = MiddlewareLifecycleProbe.CreateProbeId();
            string correlationId = $"msec-flow-{state.NextDeterministicHex(32)}";
            request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
            request.Headers.Remove("X-Correlation-Id");
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);

            string? appliedAuthHeader = request.Headers.Authorization?.ToString();
            string? appliedTenantHeader = request.Headers.TryGetValues("X-Tenant-Id", out IEnumerable<string>? tenantVals)
                ? tenantVals.FirstOrDefault()
                : null;

            int outboundBefore = GetOutboundHttpCount(state.Context.HostContext);
            long virtualGrpcBefore = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext);
            SecurityMeshHost? meshHost = state.Context.HostContext.Services.GetService<SecurityMeshHost>();
            List<ObservedSqlCommand> localSqlCommands = [];

            try
            {
                int statusCode;
                string responseBody;
                string? contentType;
                string? locationHeader;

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
                }

                bool triggeredOutboundBlock = GetOutboundHttpCount(state.Context.HostContext) > outboundBefore;
                bool hitVirtualGrpc = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext) > virtualGrpcBefore;
                IReadOnlyList<Mesh.CapturedGrpcCallRecord> virtualGrpcCalls = hitVirtualGrpc
                    ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(state.Context.HostContext, virtualGrpcBefore)
                    : [];

                IReadOnlyList<MeshHttpCallRecord> peerCalls = meshHost?.GetCallsByCorrelationId(correlationId) ?? [];
                ScopedSqlCommandSummary localSqlSummary = ScopedEfSqlAuditListener.SummarizeCommands(localSqlCommands);
                IReadOnlyList<PeerSqlWriteEventRecord> localSqlWriteEvents = localSqlSummary.WriteEvents ?? [];

                SecurityFlowStepRecord record = new(
                    stepIndex,
                    method.Method,
                    relativeUri,
                    persona,
                    jsonBody,
                    statusCode,
                    Truncate(responseBody, 200),
                    chainLabel);

                return new StepExecutionResult(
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
                    EndpointId: endpoint.EndpointId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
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
                    EndpointId: endpoint.EndpointId);
            }
        }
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
        string? preferredProperty = null)
    {
        // X4: Always record substantive INSERT tables observed during producer POST so subsequent
        // snapshots and PK diffs resolve renamed routes (e.g. /bookings -> Orders) without guessing.
        RecordObservedInsertTablesFromStep(createResult, family, state);

        string? directId = ExtractResourceId(
            state.ValuePool,
            family.ResourceFamily,
            ownerPersona,
            createResult,
            preferredProperty);

        if (!string.IsNullOrWhiteSpace(directId))
        {
            return directId;
        }

        return await ResolveCreatedEntityIdFallbackAsync(
                family,
                ownerPersona,
                createResult,
                createRequestBody,
                preKnownIds,
                beforeTableKeys,
                state,
                cancellationToken)
            .ConfigureAwait(false);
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
                state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", resolvedFromInsert);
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
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", candidateId);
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
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", diffResolvedId);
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
                        state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", onlyKey);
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
                        state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", verifiedFieldMatches[0]);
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
                    state.ValuePool.RecordValue(family.ResourceFamily, ownerPersona, "id", matchedFromList);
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

        if (family.Producers.Count > 0 && state.HasBudget(1))
        {
            ClassifiedEndpointNode producer = SelectPrimaryProducer(family);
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
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state), state, uniqueSuffix: state.NextDeterministicHex(8));

            StepExecutionResult createResult = await SendStepAsync(
                    state,
                    producer.Endpoint,
                    createUrl,
                    persona,
                    createBody,
                    stepIndex: 0,
                    chainLabel: $"SetupCreate:{persona}",
                    cancellationToken)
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
                        cancellationToken)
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

        string? pooled = state.ValuePool.GetLatestId(family.ResourceFamily, persona);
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
                state.ValuePool.RecordValue(family, SecurityPersonaDescriptor.AuthorizedOwner, "id", value);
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
                        state.ValuePool.RecordValue(family, SecurityPersonaDescriptor.AuthorizedOwner, "id", id);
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

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);

        // 4. Probe up to 1 collection Reader OR Producer per family to harvest real IDs for subsequent chains.
        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (!state.HasBudget(1))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(state.ValuePool.GetLatestId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)))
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
                        readResult);
                }
            }

            if (!string.IsNullOrWhiteSpace(state.ValuePool.GetLatestId(family.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner))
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
                string? produceBody = BuildProducerBodyJson(rootProducer.Endpoint, branchSeeds, state);
                StepExecutionResult produceResult = await SendStepAsync(
                        state,
                        rootProducer.Endpoint,
                        produceUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        produceBody,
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
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    // =========================================================================
    // Payload Synthesis & Inspection Helpers (100% Generic)
    // =========================================================================
    private string? BuildProducerBodyJson(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = null,
        SimulationExecutionState? state = null,
        string? uniqueSuffix = null)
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

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            EndpointBranchSeedCorpus? corpus = branchSeeds is not null
                && branchSeeds.TryGetValue(endpoint.EndpointId, out EndpointBranchSeedCorpus? found)
                    ? found
                    : null;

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

                    if (unwrapped == typeof(string))
                    {
                        string? matchedEnumValue = FindMatchingParsedEnumValue(prop.Name, corpus);
                        if (!string.IsNullOrWhiteSpace(matchedEnumValue))
                        {
                            baseline[jsonKey] = matchedEnumValue;
                        }
                        else if (!baseline.ContainsKey(jsonKey))
                        {
                            string suffix = string.IsNullOrWhiteSpace(uniqueSuffix) ? string.Empty : $"-{uniqueSuffix}";
                            baseline[jsonKey] = prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                                ? "11111111-1111-1111-1111-111111111111"
                                : $"valid-sample-{jsonKey}{suffix}";
                        }
                        else if (!string.IsNullOrWhiteSpace(uniqueSuffix)
                            && (string.Equals(prop.Name, "Code", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "Title", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "Name", StringComparison.OrdinalIgnoreCase)))
                        {
                            baseline[jsonKey] = $"sample-{jsonKey}-{uniqueSuffix}";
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

        return baseline.ToJsonString();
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
            IReadOnlyList<string> writableStringFields)
    {
        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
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
        string InferenceSource);

    private sealed record PrivilegeFieldCandidate(
        string DtoPropertyName,
        string DbColumnName,
        string TargetValue,
        string InferenceSource);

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

    private static List<OwnershipFieldCandidate> DiscoverOwnershipFieldCandidates(
        MApiSecurityEndpointNode mutatorEndpoint,
        string singularResourceName,
        FlowEntityRowSnapshot beforeSnapshot,
        string? jsonBody,
        IReadOnlySet<string> knownOwnerIds,
        IReadOnlySet<string> knownTenantIds)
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

        List<OwnershipFieldCandidate> candidates = [];
        HashSet<string> seenDtoNormalized = new(StringComparer.OrdinalIgnoreCase);

        // 1. Primary: Data-driven discovery from DB row snapshot (EfModelAndSql).
        if (beforeSnapshot.Found && beforeSnapshot.ColumnValues.Count > 0)
        {
            foreach ((string colName, string? rawColVal) in beforeSnapshot.ColumnValues)
            {
                if (string.IsNullOrWhiteSpace(rawColVal) || IsPrimaryKeyFieldName(colName, singularResourceName))
                {
                    continue;
                }

                string normCol = NormalizeFieldIdentifier(colName);
                if (!dtoByNormalized.TryGetValue(normCol, out string? dtoProp))
                {
                    continue;
                }

                string trimmedVal = rawColVal.Trim();
                bool isOwner = knownOwnerIds.Contains(trimmedVal);
                bool isTenant = !isOwner && knownTenantIds.Contains(trimmedVal);
                if ((isOwner || isTenant) && seenDtoNormalized.Add(normCol))
                {
                    candidates.Add(new OwnershipFieldCandidate(
                        DtoPropertyName: dtoProp,
                        DbColumnName: colName,
                        IsTenant: isTenant,
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql));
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
                candidates.Add(new OwnershipFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: jsonKey,
                    IsTenant: isTenant,
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime));
            }
        }

        // 3. Fallback hint only: OwnershipFieldNames (tagged Keyword — never promotes to Critical without DB data proof).
        foreach (string dtoProp in dtoProps)
        {
            string normDto = NormalizeFieldIdentifier(dtoProp);
            if (seenDtoNormalized.Contains(normDto) || !OwnershipFieldNames.Contains(dtoProp))
            {
                continue;
            }

            bool isTenant = string.Equals(dtoProp, "tenantId", StringComparison.OrdinalIgnoreCase);
            if (seenDtoNormalized.Add(normDto))
            {
                candidates.Add(new OwnershipFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: dtoProp,
                    IsTenant: isTenant,
                    InferenceSource: SecurityFlowInferenceSources.Keyword));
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
        KnownPrivilegeCatalog catalog)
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

            if (dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbEntry))
            {
                bool matchesKnownPrivilegeVal = !string.IsNullOrWhiteSpace(dbEntry.Value)
                    && catalog.AllPrivilegeValues.Contains(dbEntry.Value.Trim());
                bool isRoleFk = catalog.RoleFkColumns.Contains(normDto);

                if ((matchesKnownPrivilegeVal || isRoleFk) && seenNormalized.Add(normDto))
                {
                    candidates.Add(new PrivilegeFieldCandidate(
                        DtoPropertyName: dtoProp,
                        DbColumnName: dbEntry.ColName,
                        TargetValue: PickEscalatedPrivilegeValue(dbEntry.Value, catalog),
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql));
                    continue;
                }
            }

            if (jsonByNormalized.TryGetValue(normDto, out (string JsonKey, string Value) jsonEntry)
                && catalog.AllPrivilegeValues.Contains(jsonEntry.Value.Trim())
                && seenNormalized.Add(normDto))
            {
                candidates.Add(new PrivilegeFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbMatch)
                        ? dbMatch.ColName
                        : jsonEntry.JsonKey,
                    TargetValue: PickEscalatedPrivilegeValue(jsonEntry.Value, catalog),
                    InferenceSource: SecurityFlowInferenceSources.ObservedRuntime));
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

            string? currentVal = dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbMatch)
                ? dbMatch.Value
                : (jsonByNormalized.TryGetValue(normDto, out (string JsonKey, string Value) jsonMatch) ? jsonMatch.Value : null);
            string dbCol = dbByNormalized.TryGetValue(normDto, out (string ColName, string? Value) dbColMatch)
                ? dbColMatch.ColName
                : dtoProp;

            if (seenNormalized.Add(normDto))
            {
                candidates.Add(new PrivilegeFieldCandidate(
                    DtoPropertyName: dtoProp,
                    DbColumnName: dbCol,
                    TargetValue: PickEscalatedPrivilegeValue(currentVal, catalog),
                    InferenceSource: SecurityFlowInferenceSources.Keyword));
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

    private async Task RestoreGrantedPrivilegesAsync(
        ResourceFlowGraph flowGraph,
        ClassifiedEndpointNode grantEndpoint,
        string targetRoleId,
        IReadOnlyList<string> grantedFeatures,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        ClassifiedEndpointNode? revokeGrantEndpoint = flowGraph.Nodes.FirstOrDefault(n =>
            string.Equals(n.Endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase)
            && string.Equals(n.ResourceFamily, grantEndpoint.ResourceFamily, StringComparison.OrdinalIgnoreCase));

        if (revokeGrantEndpoint is null)
        {
            return;
        }

        List<string> featuresToRemove = grantedFeatures.Count > 0 ? [.. grantedFeatures] : [];
        if (featuresToRemove.Count == 0)
        {
            return;
        }

        foreach (string feature in featuresToRemove)
        {
            try
            {
                string restoreUrl = MaterializeRestoreRoute(revokeGrantEndpoint.Endpoint, targetRoleId, feature);
                _ = await SendStepAsync(
                        state,
                        revokeGrantEndpoint.Endpoint,
                        restoreUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        jsonBody: null,
                        stepIndex: 3,
                        chainLabel: "RestorePrivilegeGrant",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                state.Logger.LogWarning(
                    ex,
                    "[CombinatorialFlowMatrixRunner] Failed restoring granted privilege '{Feature}' for role '{RoleId}': {Message}",
                    feature,
                    targetRoleId,
                    ex.Message);
            }
        }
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

    private static IReadOnlyList<SecurityPersonaDescriptor> ResolveUnauthorizedPersonas(ISecurityAuthAdapter? authAdapter)
    {
        if (authAdapter is null)
        {
            return [];
        }

        List<SecurityPersonaDescriptor> personas = [];
        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker))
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
            return true;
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

    private static bool HasSqlRevocationProof(StepExecutionResult revokeResult, string? jti)
    {
        if (string.IsNullOrWhiteSpace(jti))
        {
            return false;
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
                return true;
            }
        }

        foreach (MeshHttpCallRecord peerCall in revokeResult.PeerCalls)
        {
            if (peerCall.PeerSqlWriteEvents is { Count: > 0 })
            {
                foreach (PeerSqlWriteEventRecord evt in peerCall.PeerSqlWriteEvents)
                {
                    if (evt.ReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                    {
                        return true;
                    }
                }
            }

            if (peerCall.PeerSqlWriteCount > 0)
            {
                if (peerCall.PeerSqlInsertReferencedIds is { Count: > 0 }
                    && peerCall.PeerSqlInsertReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                {
                    return true;
                }

                if (peerCall.PeerSqlMutationReferencedIds is { Count: > 0 }
                    && peerCall.PeerSqlMutationReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                {
                    return true;
                }

                if (peerCall.PeerSqlReferencedIds is { Count: > 0 }
                    && peerCall.PeerSqlReferencedIds.Any(id => !string.IsNullOrWhiteSpace(id) && jtiVariants.Contains(id.Trim())))
                {
                    return true;
                }
            }
        }

        return false;
    }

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
        string InferenceSource = SecurityFlowInferenceSources.ObservedRuntime);

    private static async Task<AttackRejectionHonesty> VerifyAttackRejectionHonestyAsync(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        StepExecutionResult attackResult,
        string controlCacheSuffix,
        Func<CancellationToken, Task<StepExecutionResult?>> ownerControlExecutor,
        CancellationToken cancellationToken)
    {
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

        bool hasKeywordDenialOrNotFound =
            FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(attackResult.ResponseBody)
            || FlowDataStateOracle.ContainsEntityNotFoundMarker(attackResult.ResponseBody);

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
            ownerOk = ownerControl is { IsSuccess: true };
            if (ownerControl is not null)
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
        string extracted = _graphBuilder.ExtractResourceFamily(seedKey);
        string extractedSingular = ResourceFlowGraphBuilder.SingularizeResourceName(extracted);
        matched.Add(extracted);

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values)
        {
            if (string.Equals(family.ResourceFamily, extracted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(family.SingularName, extractedSingular, StringComparison.OrdinalIgnoreCase)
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
        string? preferredProperty = null)
    {
        if (ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(result.ResponseBody, out _))
        {
            return null;
        }

        string? extracted = pool.ExtractAndRecordFromJson(
            resourceFamily,
            persona,
            result.ResponseBody,
            preferredProperty);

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
                    pool.RecordValue(resourceFamily, persona, preferredProperty ?? "id", segmentId);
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

            if (!string.IsNullOrWhiteSpace(resourceId))
            {
                return Uri.EscapeDataString(resourceId);
            }

            routeParamTypes.TryGetValue(paramName, out string? paramType);
            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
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
        SimulationExecutionState state)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "PUT" or "PATCH"))
        {
            return null;
        }

        string baseJson = BuildProducerBodyJson(endpoint, branchSeeds, state) ?? "{}";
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
                && corpus.StringSeeds.Count > 0)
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
        string? EndpointId = null)
    {
        public int StatusCode => Record.StatusCode;

        public IReadOnlyList<MeshHttpCallRecord> PeerCalls { get; init; } = PeerCalls ?? [];

        public IReadOnlyList<PeerSqlWriteEventRecord> LocalSqlWriteEvents { get; init; } = LocalSqlWriteEvents ?? [];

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

    private sealed class SimulationExecutionState
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly TimeSpan _timeBudget;
        private readonly int _maxRequests;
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
        private readonly HashSet<string> _sharedTenantResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> _personaRoleIds = [];
        private readonly Dictionary<string, string> _resourceTableMappings = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _prngLock = new();
        private ulong _prngState;
        private int _probesExecuted;

        public SimulationExecutionState(
            SecurityScenarioContext context,
            MuonroiSecurityTestOptions options,
            ILogger logger,
            ulong seed,
            TimeSpan timeBudget,
            int maxRequests,
            int maxFlowDepth,
            ResourceValuePool valuePool,
            ScopedEfSqlAuditListener sqlAuditListener)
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
        }

        public string? TokenRevocationEndpointId { get; }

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

        public Dictionary<string, string> OwnerBaselinePayloadOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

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
            MutableChainTypeStats stats = GetOrCreateStats(chainType);
            if (completed)
            {
                stats.Completed++;
                FlowChainsCompleted++;
            }

            if (string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            {
                stats.Evaluated++;
                stats.Pass++;
                FlowChainsEvaluated++;
            }
            else if (string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                stats.Evaluated++;
                stats.Fail++;
                FlowChainsEvaluated++;
            }
            else
            {
                stats.NotEvaluated++;
            }

            string normalizedDetails = EnsureInferenceSourceTag(details, SecurityFlowInferenceSources.ObservedRuntime);
            OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: ruleId,
                Persona: persona.ToString(),
                EndpointId: endpointId,
                Outcome: outcome,
                StatusCode: statusCode,
                Reason: reason,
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

        public bool HasBudget(int requiredRequests)
        {
            if (_stopwatch.Elapsed >= _timeBudget)
            {
                return false;
            }

            return Volatile.Read(ref _probesExecuted) + requiredRequests <= _maxRequests;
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
