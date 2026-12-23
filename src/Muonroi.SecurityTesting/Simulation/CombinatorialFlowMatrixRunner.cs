using System.Diagnostics;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Executes the 4D Combinatorial API Flow Matrix Engine (<c>MSEC303</c> and <c>MSEC308</c>) across
/// six high-yield multi-step chains with causal pruning, second-order canary attribution, deterministic
/// budgeting, and Delta-Debugging transcript shrinking.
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
    private const ulong DefaultSeed = 0x4D53454353494D31UL;
    private const int DefaultMaxRequests = 2000;
    private const int DefaultMaxFlowDepth = 4;
    private static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromMinutes(15);

    private const string TemplateCanaryToken = "{{1337*7331}}";
    private const string TemplateEvaluatedMarker = "9801547";
    private const string OutboundCanaryHost = "169.254.169.254";
    private const string OutboundCanaryPathToken = "muonroi-2nd-order";
    private const string SqlSecondOrderCanaryToken = "__MUONROI_TAINT_SECOND_ORDER_SQL__";
    private const string LogSecondOrderCanaryToken = "__MUONROI_SENSITIVE_SECOND_ORDER_LOG_991__";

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
        "name"
    };

    private static readonly string[] FallbackCanaryFields =
    [
        "displayName",
        "name",
        "bio",
        "description",
        "notes"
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

        ulong seed = NormalizeSeed(effectiveOptions.SimulationSeed);
        TimeSpan timeBudget = NormalizeTimeBudget(effectiveOptions.SimulationTimeBudget);
        int maxRequests = effectiveOptions.MaxSimulationRequests > 0
            ? effectiveOptions.MaxSimulationRequests
            : DefaultMaxRequests;
        int maxFlowDepth = effectiveOptions.MaxFlowDepth > 0
            ? effectiveOptions.MaxFlowDepth
            : DefaultMaxFlowDepth;

        ResourceFlowGraph flowGraph = _graphBuilder.Build(context.Graph, effectiveOptions.ResourceFlowLinks);
        ResourceValuePool valuePool = new(activeLogger);

        SimulationExecutionState state = new(
            context,
            activeLogger,
            seed,
            timeBudget,
            maxRequests,
            maxFlowDepth,
            valuePool);

        // Pre-seed value pool from explicit SeededEntityIds and sibling Reader endpoints (supports bool-returning RPC producers).
        await WarmupResourceValuePoolAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Tier S: Execute the six high-yield multi-step combinatorial flow chains with causal pruning.
        await ExecuteChainC1PostTransitionMutationAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC2SecondOrderCanaryAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC3CrossResourceReferencePivotAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC4UseAfterDeleteAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC5PostRevokeWindowAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);
        await ExecuteChainC6CrossEndpointConcurrentRaceAsync(flowGraph, state, cancellationToken).ConfigureAwait(false);

        // Tier A: Deterministic time-budgeted adaptive random walk exploring variable-depth chains with IL branch seeds.
        if (effectiveOptions.EnableAdaptiveRandomWalk && effectiveOptions.MaxAdaptiveWalkChains > 0)
        {
            await ExecuteTierAAdaptiveRandomWalkAsync(
                    flowGraph,
                    state,
                    effectiveOptions,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(effectiveOptions.SimulationCheckpointOutputPath))
        {
            await WriteSimulationCheckpointAsync(
                    effectiveOptions.SimulationCheckpointOutputPath,
                    state,
                    status: state.HaltedByMemoryWatchdog ? "HaltedByMemoryWatchdog" : "Completed",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        activeLogger.LogInformation(
            "[CombinatorialFlowMatrixRunner] Completed simulation (Seed={Seed}): FlowChains={FlowChains}, Probes={Probes}, Findings={Findings}, Transcripts={Transcripts}, HaltedByMemoryWatchdog={Watchdog}.",
            seed,
            state.FlowChainsExecuted,
            state.ProbesExecuted,
            state.Findings.Count,
            state.Transcripts.Count,
            state.HaltedByMemoryWatchdog);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = state.Findings,
            FlowChainsExecuted = state.FlowChainsExecuted,
            ProbesExecuted = state.ProbesExecuted,
            Transcripts = state.Transcripts
        };
    }

    private async Task ExecuteChainC1PostTransitionMutationAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count == 0 || family.Transitions.Count == 0 || family.Mutators.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = family.Producers[0];

            foreach (ClassifiedEndpointNode transition in family.Transitions)
            {
                foreach (ClassifiedEndpointNode mutator in family.Mutators)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 3))
                    {
                        return;
                    }

                    state.FlowChainsExecuted++;
                    List<SecurityFlowStepRecord> steps = [];

                    // Step 1: Producer creates a fresh resource as AuthorizedOwner.
                    string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
                    string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state));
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
                        continue;
                    }

                    string? createdId = ExtractResourceId(
                        state.ValuePool,
                        family.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        createResult);

                    if (string.IsNullOrWhiteSpace(createdId))
                    {
                        continue;
                    }

                    // Step 2: Transition the resource into an approved/locked/finalized state.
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

                    // Causal pruning: only attempt post-transition mutation when the transition succeeded.
                    if (!transitionResult.IsSuccess)
                    {
                        continue;
                    }

                    // Step 3: Attempt to mutate the already-transitioned resource.
                    string mutateUrl = MaterializeRoute(mutator.Endpoint, createdId);
                    string mutateBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint);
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

                    if (!mutateResult.IsSuccess)
                    {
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

                    state.AddFindingIfUnique(
                        dedupKey: $"C1|{mutator.Endpoint.EndpointId}|{transition.Endpoint.EndpointId}",
                        new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC303,
                            Severity = MSecuritySeverity.Critical,
                            OwaspApiCategory = "API6:2023",
                            OwaspTop10Category = "A04:2025",
                            CweId = "CWE-841",
                            EndpointId = mutator.Endpoint.EndpointId,
                            LocationType = mutator.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                            LocationMember = mutator.Endpoint.Transport.ActionMethodName ?? Name,
                            Message = $"Post-transition mutation allowed on '{family.ResourceFamily}' (id={createdId}): '{mutator.Endpoint.EndpointId}' returned HTTP {mutateResult.StatusCode} after '{transition.Endpoint.EndpointId}' succeeded with HTTP {transitionResult.StatusCode}.",
                            Evidence = FormatStepChainEvidence(minimal),
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                }
            }
        }
    }

    private async Task ExecuteChainC2SecondOrderCanaryAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2 || flowGraph.ConsumerExporters.Count == 0)
        {
            return;
        }

        List<ClassifiedEndpointNode> writers = [.. flowGraph.Producers, .. flowGraph.Mutators];
        if (writers.Count == 0)
        {
            return;
        }

        List<ISecondOrderTaintSinkMonitor> registeredMonitors = state.Context.HostContext.Services
            .GetServices<ISecondOrderTaintSinkMonitor>()
            .ToList();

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

        foreach (ClassifiedEndpointNode writer in writers)
        {
            foreach ((string kind, string canaryToken, string cweId) in canaries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 2))
                {
                    return;
                }

                (string? canaryBody, string injectedField) = BuildCanaryBodyJson(writer.Endpoint, canaryToken);
                if (canaryBody is null)
                {
                    continue;
                }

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

                // Causal pruning: only probe downstream consumers if the canary was accepted and stored.
                if (!writeResult.IsSuccess)
                {
                    continue;
                }

                string? resourceId = ExtractResourceId(
                    state.ValuePool,
                    writer.ResourceFamily,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    writeResult) ?? existingId;

                SecondOrderCanaryEntry canaryEntry = new(
                    CanaryToken: canaryToken,
                    Kind: kind,
                    InjectedEndpointId: writer.Endpoint.EndpointId,
                    InjectedField: injectedField,
                    ResourceId: resourceId);

                List<ISecondOrderTaintSinkMonitor> matchingMonitors = registeredMonitors
                    .Where(m => string.Equals(m.SinkKind, kind, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (ClassifiedEndpointNode consumer in flowGraph.ConsumerExporters)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!state.HasBudget(requiredRequests: 1))
                    {
                        return;
                    }

                    state.FlowChainsExecuted++;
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
                        ? BuildProducerBodyJson(consumer.Endpoint, GetBranchSeeds(state))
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

                    if (detectionReason is null)
                    {
                        continue;
                    }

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
                            Evidence = $"Stored at Step 1 ({canaryEntry.InjectedEndpointId}, Field={canaryEntry.InjectedField}) -> Triggered at Step 2 ({consumer.Endpoint.EndpointId}); Detection={detectionReason}; {FormatStepChainEvidence(minimal)}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                }
            }
        }
    }

    private async Task ExecuteChainC3CrossResourceReferencePivotAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2 || flowGraph.CrossResourceLinks.Count == 0)
        {
            return;
        }

        SecurityPersonaDescriptor? secondaryPersona = ResolveSecondaryPersona(state.Context.AuthAdapter);
        if (!secondaryPersona.HasValue)
        {
            return;
        }

        foreach (InferredResourceLink link in flowGraph.CrossResourceLinks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 2))
            {
                return;
            }

            state.FlowChainsExecuted++;
            List<SecurityFlowStepRecord> steps = [];

            // Step 1: AuthorizedOwner creates Resource 1 and captures idA.
            string produceUrl = MaterializeRoute(link.Producer.Endpoint, resourceId: null);
            string? produceBody = BuildProducerBodyJson(link.Producer.Endpoint, GetBranchSeeds(state));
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
                continue;
            }

            string? idA = ExtractResourceId(
                state.ValuePool,
                link.Producer.ResourceFamily,
                SecurityPersonaDescriptor.AuthorizedOwner,
                produceResult,
                preferredProperty: link.ProducerJsonProperty);

            if (string.IsNullOrWhiteSpace(idA))
            {
                continue;
            }

            // Step 2: Secondary persona (CrossTenantAttacker or IntraTenantNonOwner) calls Resource 2
            // referencing User A's idA in the inferred or explicit FK-less field.
            (string consumerUrl, string? consumerBody) = BuildCrossResourcePivotRequest(link, idA);
            StepExecutionResult pivotResult = await SendStepAsync(
                    state,
                    link.Consumer.Endpoint,
                    consumerUrl,
                    secondaryPersona.Value,
                    consumerBody,
                    stepIndex: 1,
                    chainLabel: "SecondaryCrossResourcePivot",
                    cancellationToken)
                .ConfigureAwait(false);
            steps.Add(pivotResult.Record);

            if (!pivotResult.IsSuccess)
            {
                continue;
            }

            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    requiredLabels: ["OwnerCreateResource1", "SecondaryCrossResourcePivot"],
                    cancellationToken)
                .ConfigureAwait(false);

            string chainName = $"C3:CrossResourcePivot:{link.Producer.ResourceFamily}->{link.Consumer.ResourceFamily}:{link.ConsumerParameterOrProperty}";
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
                dedupKey: $"C3|{link.Producer.Endpoint.EndpointId}|{link.Consumer.Endpoint.EndpointId}|{link.ConsumerParameterOrProperty}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = link.Consumer.Endpoint.EndpointId,
                    LocationType = link.Consumer.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = link.Consumer.Endpoint.Transport.ActionMethodName ?? link.ConsumerParameterOrProperty,
                    Message = $"FK-less cross-resource BOLA pivot: {secondaryPersona.Value} attached or accessed {SecurityPersonaDescriptor.AuthorizedOwner}'s '{link.Producer.ResourceFamily}' (id={idA}) via '{link.Consumer.Endpoint.EndpointId}' field '{link.ConsumerParameterOrProperty}' (HTTP {pivotResult.StatusCode}).",
                    Evidence = $"OwnerResource={link.Producer.ResourceFamily}:{idA}; SecondaryPersona={secondaryPersona.Value}; LinkedField={link.ConsumerParameterOrProperty}; {FormatStepChainEvidence(minimal)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
        }
    }

    private async Task ExecuteChainC4UseAfterDeleteAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 3)
        {
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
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

            ClassifiedEndpointNode producer = family.Producers[0];
            ClassifiedEndpointNode deleter = family.Deleters[0];

            foreach (ClassifiedEndpointNode sibling in itemScopedSiblings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 3))
                {
                    return;
                }

                state.FlowChainsExecuted++;
                List<SecurityFlowStepRecord> steps = [];

                // Step 1: Create resource.
                string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
                string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state));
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
                    continue;
                }

                string? createdId = ExtractResourceId(
                    state.ValuePool,
                    family.ResourceFamily,
                    SecurityPersonaDescriptor.AuthorizedOwner,
                    createResult);

                if (string.IsNullOrWhiteSpace(createdId))
                {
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
                    continue;
                }

                // Step 3: Invoke sibling Reader/Mutator/Transition on the SAME deleted resource ID.
                string zombieUrl = MaterializeRoute(sibling.Endpoint, createdId);
                string? zombieBody = sibling.Archetype == SecurityEndpointArchetype.Mutator
                    ? BuildPostTransitionMutationBodyJson(sibling.Endpoint)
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

                if (!zombieResult.IsSuccess)
                {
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
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-672",
                        EndpointId = sibling.Endpoint.EndpointId,
                        LocationType = sibling.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                        LocationMember = sibling.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Use-after-delete zombie action succeeded on '{family.ResourceFamily}' (id={createdId}): '{sibling.Endpoint.EndpointId}' returned HTTP {zombieResult.StatusCode} after '{deleter.Endpoint.EndpointId}' returned HTTP {deleteResult.StatusCode}.",
                        Evidence = FormatStepChainEvidence(minimal),
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
            }
        }
    }

    private async Task ExecuteChainC5PostRevokeWindowAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2
            || state.Context.AuthAdapter is null
            || !state.Context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken))
        {
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count == 0)
            {
                continue;
            }

            List<ClassifiedEndpointNode> postRevokeTargets = [
                .. family.Readers,
                .. family.Transitions,
                .. family.ConsumerExporters
            ];

            if (postRevokeTargets.Count == 0)
            {
                continue;
            }

            ClassifiedEndpointNode producer = family.Producers[0];
            if (!state.HasBudget(requiredRequests: 2))
            {
                return;
            }

            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state));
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

            string? createdId = ExtractResourceId(
                state.ValuePool,
                family.ResourceFamily,
                SecurityPersonaDescriptor.AuthorizedOwner,
                createResult);

            foreach (ClassifiedEndpointNode target in postRevokeTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(requiredRequests: 1))
                {
                    return;
                }

                state.FlowChainsExecuted++;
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
                        cancellationToken)
                    .ConfigureAwait(false);

                if (revokedResult.SkippedUnsupported || !revokedResult.IsSuccess)
                {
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
                        Message = $"Post-revoke token replay accepted on '{target.Endpoint.EndpointId}': HTTP {revokedResult.StatusCode} returned for RevokedToken persona.",
                        Evidence = FormatStepChainEvidence(minimal),
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
            }
        }
    }

    private async Task ExecuteChainC6CrossEndpointConcurrentRaceAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (state.MaxFlowDepth < 2)
        {
            return;
        }

        foreach (ResourceFamilyGroup family in flowGraph.Families.Values.OrderBy(static f => f.ResourceFamily, StringComparer.OrdinalIgnoreCase))
        {
            if (family.Producers.Count == 0 || family.Transitions.Count == 0 || family.Mutators.Count == 0)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!state.HasBudget(requiredRequests: 3))
            {
                return;
            }

            ClassifiedEndpointNode producer = family.Producers[0];
            ClassifiedEndpointNode transition = family.Transitions[0];
            ClassifiedEndpointNode mutator = family.Mutators[0];

            state.FlowChainsExecuted++;
            string createUrl = MaterializeRoute(producer.Endpoint, resourceId: null);
            string? createBody = BuildProducerBodyJson(producer.Endpoint, GetBranchSeeds(state));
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
                continue;
            }

            string? createdId = ExtractResourceId(
                state.ValuePool,
                family.ResourceFamily,
                SecurityPersonaDescriptor.AuthorizedOwner,
                createResult);

            if (string.IsNullOrWhiteSpace(createdId))
            {
                continue;
            }

            TaskCompletionSource<bool> launchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            string transitionUrl = MaterializeRoute(transition.Endpoint, createdId);
            string? transitionBody = BuildTransitionOrEmptyBodyJson(transition.Endpoint);
            string mutateUrl = MaterializeRoute(mutator.Endpoint, createdId);
            string mutateBody = BuildPostTransitionMutationBodyJson(mutator.Endpoint);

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

            string? transitionDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceTransition.ProbeId);
            string? mutateDiag = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, raceMutate.ProbeId);
            IConfiguration? configuration = state.Context.HostContext.Services.GetService<IConfiguration>();

            bool transitionCrashed = raceTransition.StatusCode >= 500
                && !RuntimeFailureClassifier.IsDownstreamUnavailable(raceTransition.StatusCode, raceTransition.ResponseBody, transitionDiag)
                && !RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(transitionDiag, raceTransition.ResponseBody)
                && !RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(raceTransition.ResponseBody, transitionDiag, out _)
                && !RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                    raceTransition.HitVirtualGrpc,
                    raceTransition.StatusCode,
                    raceTransition.ResponseBody,
                    transitionDiag,
                    raceTransition.VirtualGrpcCalls)
                && !RuntimeFailureClassifier.TryDetectServiceRegistrationGap(raceTransition.ResponseBody, transitionDiag, configuration, out _, out _);
            bool mutateCrashed = raceMutate.StatusCode >= 500
                && !RuntimeFailureClassifier.IsDownstreamUnavailable(raceMutate.StatusCode, raceMutate.ResponseBody, mutateDiag)
                && !RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(mutateDiag, raceMutate.ResponseBody)
                && !RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(raceMutate.ResponseBody, mutateDiag, out _)
                && !RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                    raceMutate.HitVirtualGrpc,
                    raceMutate.StatusCode,
                    raceMutate.ResponseBody,
                    mutateDiag,
                    raceMutate.VirtualGrpcCalls)
                && !RuntimeFailureClassifier.TryDetectServiceRegistrationGap(raceMutate.ResponseBody, mutateDiag, configuration, out _, out _);
            if (!transitionCrashed && !mutateCrashed)
            {
                continue;
            }

            List<SecurityFlowStepRecord> steps = [createResult.Record, raceTransition.Record, raceMutate.Record];
            IReadOnlyList<SecurityFlowStepRecord> minimal = await ShrinkCausalTranscriptAsync(
                    steps,
                    requiredLabels: ["RaceSetupCreate", "ConcurrentTransition", "ConcurrentMutate"],
                    cancellationToken)
                .ConfigureAwait(false);

            ClassifiedEndpointNode crashedEndpoint = transitionCrashed ? transition : mutator;
            int crashedStatus = transitionCrashed ? raceTransition.StatusCode : raceMutate.StatusCode;

            string chainName = $"C6:CrossEndpointRace:{family.ResourceFamily}:{transition.Endpoint.EndpointId}||{mutator.Endpoint.EndpointId}";
            state.Transcripts.Add(new SecurityFlowTranscript
            {
                Seed = state.Seed,
                ChainName = chainName,
                RuleId = MSecurityRuleIds.MSEC303,
                EndpointId = crashedEndpoint.Endpoint.EndpointId,
                OriginalSteps = steps,
                MinimalShrunkSteps = minimal
            });

            state.AddFindingIfUnique(
                dedupKey: $"C6|{family.ResourceFamily}|{transition.Endpoint.EndpointId}|{mutator.Endpoint.EndpointId}",
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC303,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-362",
                    EndpointId = crashedEndpoint.Endpoint.EndpointId,
                    LocationType = crashedEndpoint.Endpoint.Transport.ControllerTypeName ?? nameof(CombinatorialFlowMatrixRunner),
                    LocationMember = crashedEndpoint.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Cross-endpoint concurrent race between '{transition.Endpoint.EndpointId}' and '{mutator.Endpoint.EndpointId}' on '{family.ResourceFamily}' (id={createdId}) triggered HTTP {crashedStatus}.",
                    Evidence = FormatStepChainEvidence(minimal),
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
        }
    }

    private Task<IReadOnlyList<SecurityFlowStepRecord>> ShrinkCausalTranscriptAsync(
        IReadOnlyList<SecurityFlowStepRecord> steps,
        IReadOnlyList<string> requiredLabels,
        CancellationToken cancellationToken)
    {
        HashSet<string> requiredSet = new(requiredLabels, StringComparer.OrdinalIgnoreCase);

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

    private static async Task<StepExecutionResult> SendStepAsync(
        SimulationExecutionState state,
        MApiSecurityEndpointNode endpoint,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string? jsonBody,
        int stepIndex,
        string chainLabel,
        CancellationToken cancellationToken)
    {
        HttpMethod method = new(endpoint.Transport.HttpMethod);

        using HttpRequestMessage? request = await state.Context
            .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint, jsonBody, cancellationToken)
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

        state.IncrementProbes();
        string probeId = MiddlewareLifecycleProbe.CreateProbeId();
        request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);

        // Snapshot outbound/virtual gRPC counters strictly around SendAsync (after auth setup).
        int outboundBefore = GetOutboundHttpCount(state.Context.HostContext);
        long virtualGrpcBefore = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext);

        try
        {
            using HttpResponseMessage response = await state.Context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            bool triggeredOutboundBlock = GetOutboundHttpCount(state.Context.HostContext) > outboundBefore;
            bool hitVirtualGrpc = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(state.Context.HostContext) > virtualGrpcBefore;
            IReadOnlyList<Mesh.CapturedGrpcCallRecord> virtualGrpcCalls = hitVirtualGrpc
                ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(state.Context.HostContext, virtualGrpcBefore)
                : [];

            int statusCode = (int)response.StatusCode;
            string responseBody = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            string? locationHeader = response.Headers.Location?.ToString();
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
                VirtualGrpcCalls: virtualGrpcCalls);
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
                VirtualGrpcCalls: virtualGrpcCalls);
        }
    }

    private string? BuildProducerBodyJson(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = null)
    {
        JsonObject? baseline = _boundaryExtractor.BuildBaselinePayload(endpoint);
        if (baseline is null && !RequiresRequestBody(endpoint))
        {
            return null;
        }

        baseline ??= new JsonObject();

        // Populate DTO properties that have no FluentValidation rule and align string-encoded enums
        // with dynamically parsed enum types discovered from IL (e.g., Enum.TryParse<LicenseTier>(request.Tier)).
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
                            baseline[jsonKey] = prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                                ? "11111111-1111-1111-1111-111111111111"
                                : "valid-sample-value";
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
                        else if (unwrapped == typeof(int) || unwrapped == typeof(long))
                        {
                            baseline[jsonKey] = 30;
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

    private string BuildPostTransitionMutationBodyJson(MApiSecurityEndpointNode endpoint)
    {
        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
        bool mutatedAnyField = false;

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = ExtractLeafName(field.FieldPath);
            if (NumericMutationFieldNames.Contains(leaf) && IsNumericType(field.TypeName))
            {
                SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create(1));
                mutatedAnyField = true;
            }
            else if (TextMutationFieldNames.Contains(leaf) && IsStringType(field.TypeName))
            {
                SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create("Modified"));
                mutatedAnyField = true;
            }
        }

        if (!mutatedAnyField)
        {
            payload["amount"] = 1;
            payload["price"] = 1;
            payload["total"] = 1;
            payload["status"] = "Modified";
        }

        return payload.ToJsonString();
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
        List<MFieldConstraintDescriptor> stringFields = endpoint.ValidationAndStorage.FieldConstraints
            .Where(f => IsStringType(f.TypeName)
                && !f.IsEmail
                && string.IsNullOrWhiteSpace(f.RegexPattern)
                && (!f.MaxLength.HasValue || f.MaxLength.Value >= canaryToken.Length))
            .ToList();

        // Prefer descriptive text fields ahead of identifier fields.
        List<MFieldConstraintDescriptor> nonIdStringFields = stringFields
            .Where(static f => !ExtractLeafName(f.FieldPath).EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            .ToList();

        List<MFieldConstraintDescriptor> targetFields = nonIdStringFields.Count > 0
            ? nonIdStringFields
            : stringFields;

        if (targetFields.Count > 0)
        {
            foreach (MFieldConstraintDescriptor field in targetFields)
            {
                SetCamelCaseProperty(payload, field.FieldPath, JsonValue.Create(canaryToken));
            }

            return (payload.ToJsonString(), targetFields[0].FieldPath);
        }

        foreach (string fallbackField in FallbackCanaryFields)
        {
            payload[fallbackField] = canaryToken;
        }

        return (payload.ToJsonString(), FallbackCanaryFields[0]);
    }

    private (string RequestUrl, string? JsonBody) BuildCrossResourcePivotRequest(
        InferredResourceLink link,
        string foreignId)
    {
        if (string.Equals(link.TargetBindingSource, "Route", StringComparison.OrdinalIgnoreCase))
        {
            string routeUrl = MaterializeRoute(
                link.Consumer.Endpoint,
                resourceId: foreignId,
                namedOverride: (link.ConsumerParameterOrProperty, foreignId));
            string? body = RequiresRequestBody(link.Consumer.Endpoint)
                ? BuildProducerBodyJson(link.Consumer.Endpoint)
                : null;
            return (routeUrl, body);
        }

        string baseUrl = MaterializeRoute(link.Consumer.Endpoint, resourceId: null);
        if (string.Equals(link.TargetBindingSource, "Query", StringComparison.OrdinalIgnoreCase))
        {
            string separator = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string urlWithQuery = $"{baseUrl}{separator}{Uri.EscapeDataString(link.ConsumerParameterOrProperty)}={Uri.EscapeDataString(foreignId)}";
            string? body = RequiresRequestBody(link.Consumer.Endpoint)
                ? BuildProducerBodyJson(link.Consumer.Endpoint)
                : null;
            return (urlWithQuery, body);
        }

        JsonObject payload = _boundaryExtractor.BuildBaselinePayload(link.Consumer.Endpoint) ?? new JsonObject();
        JsonNode typedValue = ConvertIdForField(link.Consumer.Endpoint, link.ConsumerParameterOrProperty, foreignId);
        SetCamelCaseProperty(payload, link.ConsumerParameterOrProperty, typedValue);

        return (baseUrl, payload.ToJsonString());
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

    private static string? ExtractResourceId(
        ResourceValuePool pool,
        string resourceFamily,
        SecurityPersonaDescriptor persona,
        StepExecutionResult result,
        string? preferredProperty = null)
    {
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

    private static SecurityPersonaDescriptor? ResolveSecondaryPersona(ISecurityAuthAdapter? authAdapter)
    {
        if (authAdapter is null)
        {
            return null;
        }

        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker))
        {
            return SecurityPersonaDescriptor.CrossTenantAttacker;
        }

        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner))
        {
            return SecurityPersonaDescriptor.IntraTenantNonOwner;
        }

        return null;
    }

    private static bool HasRoutePlaceholder(MApiSecurityEndpointNode endpoint)
    {
        return !string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            && RoutePlaceholderRegex.IsMatch(endpoint.Transport.RouteTemplate);
    }

    private static bool RequiresRequestBody(MApiSecurityEndpointNode endpoint)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        return verb is "POST" or "PUT" or "PATCH";
    }

    private static string MaterializeRoute(
        MApiSecurityEndpointNode endpoint,
        string? resourceId,
        (string Name, string Value)? namedOverride = null)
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
                return Guid.NewGuid().ToString("D");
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

    private async Task WarmupResourceValuePoolAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        CancellationToken cancellationToken)
    {
        foreach ((string key, string value) in state.Context.SeededEntityIds)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            string family = _graphBuilder.ExtractResourceFamily(key);
            state.ValuePool.RecordValue(family, SecurityPersonaDescriptor.AuthorizedOwner, "id", value);
        }

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds = GetBranchSeeds(state);

        // Probe up to 1 collection Reader OR Producer per family to harvest real IDs for subsequent C1-C6 & Tier A chains.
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
                static r => !RoutePlaceholderRegex.IsMatch(r.Endpoint.Transport.RouteTemplate ?? string.Empty));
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
                static p => !RoutePlaceholderRegex.IsMatch(p.Endpoint.Transport.RouteTemplate ?? string.Empty));
            if (rootProducer is not null)
            {
                string produceUrl = MaterializeRoute(rootProducer.Endpoint, resourceId: null);
                string? produceBody = BuildProducerBodyJson(rootProducer.Endpoint, branchSeeds);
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

                if (produceResult.IsSuccess && !string.IsNullOrWhiteSpace(produceResult.ResponseBody))
                {
                    _ = ExtractResourceId(
                        state.ValuePool,
                        family.ResourceFamily,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        produceResult);
                }
            }
        }
    }

    private async Task ExecuteTierAAdaptiveRandomWalkAsync(
        ResourceFlowGraph flowGraph,
        SimulationExecutionState state,
        MuonroiSecurityTestOptions effectiveOptions,
        CancellationToken cancellationToken)
    {
        int maxWalkChains = effectiveOptions.MaxAdaptiveWalkChains;
        if (flowGraph.Nodes.Count < 2 || state.MaxFlowDepth < 2)
        {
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

        List<ClassifiedEndpointNode> orderedNodes = flowGraph.Nodes
            .OrderBy(static n => n.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Entry points prefer state-producing or reading endpoints.
        List<ClassifiedEndpointNode> entryNodes = orderedNodes
            .Where(static n => n.Archetype is SecurityEndpointArchetype.Producer
                or SecurityEndpointArchetype.Reader
                or SecurityEndpointArchetype.PrivilegeSession
                or SecurityEndpointArchetype.Mutator)
            .ToList();
        if (entryNodes.Count == 0)
        {
            entryNodes = orderedNodes;
        }

        ulong prng = state.Seed ^ 0x9E3779B97F4A7C15UL;
        int cappedChains = Math.Clamp(maxWalkChains, 1, 5000);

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
                return;
            }

            state.FlowChainsExecuted++;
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

            for (int stepIdx = 0; stepIdx < chainLength; stepIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.HasBudget(1))
                {
                    break;
                }

                string? pooledId = state.ValuePool.GetLatestId(current.ResourceFamily, SecurityPersonaDescriptor.AuthorizedOwner)
                    ?? state.ValuePool.GetLatestId(current.ResourceFamily);
                string url = MaterializeRoute(current.Endpoint, pooledId);

                SecurityPersonaDescriptor persona = stepIdx == 0
                    ? SecurityPersonaDescriptor.AuthorizedOwner
                    : PickWalkPersona(ref prng, current);

                string? body = BuildWalkRequestBody(state.Logger, current.Endpoint, pooledId, branchSeeds, ref prng);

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
                bool stepTriggeredOutboundBlock = stepResult.TriggeredOutboundBlock;
                bool stepHitVirtualGrpc = stepResult.HitVirtualGrpc;

                steps.Add(stepResult.Record);
                replayPlan.Add((current, url, persona, body));

                if (stepResult.IsSuccess && !string.IsNullOrWhiteSpace(stepResult.ResponseBody))
                {
                    _ = ExtractResourceId(
                        state.ValuePool,
                        current.ResourceFamily,
                        persona,
                        stepResult);
                }

                bool isUnhandled5xx = stepResult.StatusCode >= 500;
                bool leaksStackTrace = !isDevelopment
                    && !string.IsNullOrWhiteSpace(stepResult.ResponseBody)
                    && (stepResult.ResponseBody.Contains("   at ", StringComparison.Ordinal)
                        || stepResult.ResponseBody.Contains("StackTrace", StringComparison.Ordinal));

                // Ignore sandbox-blocked downstream HTTP 500s unless stack traces leaked, and ignore
                // standard ASP.NET Core 503 Service Unavailable responses on infrastructure health routes (/health/*).
                bool isHealthEndpoint503 = stepResult.StatusCode == StatusCodes.Status503ServiceUnavailable
                    && IsInfrastructureHealthRoute(current.Endpoint.Transport.RouteTemplate);
                if ((isUnhandled5xx && !stepTriggeredOutboundBlock && !isHealthEndpoint503) || leaksStackTrace)
                {
                    string? stepDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, stepResult.ProbeId);
                    string probeMeta = string.IsNullOrWhiteSpace(stepResult.ProbeId) ? string.Empty : $"ProbeId={stepResult.ProbeId}; ";
                    string exceptionMeta = string.IsNullOrWhiteSpace(stepDiagnostics) ? string.Empty : $"; {stepDiagnostics}";

                    if (!leaksStackTrace && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(stepDiagnostics, stepResult.ResponseBody))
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
                        break;
                    }

                    if (!leaksStackTrace && RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                        stepHitVirtualGrpc,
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
                        break;
                    }

                    if (!leaksStackTrace && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(stepResult.ResponseBody, stepDiagnostics, out string? missingObject))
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
                        break;
                    }

                    if (!leaksStackTrace && RuntimeFailureClassifier.IsDownstreamUnavailable(stepResult.StatusCode, stepResult.ResponseBody, stepDiagnostics))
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
                        break;
                    }

                    IConfiguration? walkConfiguration = state.Context.HostContext.Services.GetService<IConfiguration>();
                    if (!leaksStackTrace && RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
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

    private async Task<bool> ReplayWalkForFailureAsync(
        SimulationExecutionState state,
        IReadOnlyList<SecurityFlowStepRecord> candidateSteps,
        Dictionary<int, MApiSecurityEndpointNode> endpointByStepIndex,
        int targetFailingStepIndex,
        bool isDevelopment,
        CancellationToken cancellationToken)
    {
        // Shrunk chain MUST preserve the exact original failing endpoint as its terminal step.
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
            bool triggeredOutboundBlock = replay.TriggeredOutboundBlock;
            bool replayHitVirtualGrpc = replay.HitVirtualGrpc;

            if (i == candidateSteps.Count - 1)
            {
                string? replayDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(state.Context.HostContext, replay.ProbeId);
                IConfiguration? replayConfiguration = state.Context.HostContext.Services.GetService<IConfiguration>();
                bool is5xx = replay.StatusCode >= 500
                    && !RuntimeFailureClassifier.IsDownstreamUnavailable(replay.StatusCode, replay.ResponseBody, replayDiagnostics)
                    && !RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(replayDiagnostics, replay.ResponseBody)
                    && !RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(replay.ResponseBody, replayDiagnostics, out _)
                    && !RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                        replayHitVirtualGrpc,
                        replay.StatusCode,
                        replay.ResponseBody,
                        replayDiagnostics,
                        replay.VirtualGrpcCalls)
                    && !RuntimeFailureClassifier.TryDetectServiceRegistrationGap(replay.ResponseBody, replayDiagnostics, replayConfiguration, out _, out _);
                bool leaks = !isDevelopment
                    && !string.IsNullOrWhiteSpace(replay.ResponseBody)
                    && (replay.ResponseBody.Contains("   at ", StringComparison.Ordinal)
                        || replay.ResponseBody.Contains("StackTrace", StringComparison.Ordinal));

                return (is5xx && !triggeredOutboundBlock) || leaks;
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
        // 75% bias toward causally related endpoints (same resource family or cross-resource link)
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

    private static SecurityPersonaDescriptor PickWalkPersona(ref ulong prng, ClassifiedEndpointNode node)
    {
        if (node.Endpoint.EndpointAuth.HasAllowAnonymous || node.Endpoint.EndpointAuth.HasPublicEndpointAttribute)
        {
            return SecurityPersonaDescriptor.AuthorizedOwner;
        }

        return (NextRandom(ref prng) % 5UL) switch
        {
            0 => SecurityPersonaDescriptor.CrossTenantAttacker,
            1 => SecurityPersonaDescriptor.InsufficientPermissionOrRole,
            _ => SecurityPersonaDescriptor.AuthorizedOwner
        };
    }

    private string? BuildWalkRequestBody(
        ILogger activeLogger,
        MApiSecurityEndpointNode endpoint,
        string? pooledId,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus>? branchSeeds,
        ref ulong prng)
    {
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("POST" or "PUT" or "PATCH"))
        {
            return null;
        }

        string baseJson = BuildProducerBodyJson(endpoint, branchSeeds) ?? "{}";
        try
        {
            JsonObject obj = JsonNode.Parse(baseJson)?.AsObject() ?? new JsonObject();

            // Inject pooled resource ID into any *Id or *Key body property for RPC commands (e.g. LockUser, DeleteUser, RevokeLicense).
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

            // Inject an IL branch seed into a matching property when available.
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

    private static ulong NormalizeSeed(ulong seed) => seed == 0UL ? DefaultSeed : seed;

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
        IReadOnlyList<Mesh.CapturedGrpcCallRecord>? VirtualGrpcCalls = null)
    {
        public int StatusCode => Record.StatusCode;

        public bool IsSuccess => !SkippedUnsupported && StatusCode is >= 200 and <= 299 && !IsLogicalFailureEnvelope(ResponseBody);

        private static bool IsLogicalFailureEnvelope(string? responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if ((prop.Name.Equals("isOK", StringComparison.OrdinalIgnoreCase)
                         || prop.Name.Equals("isOk", StringComparison.OrdinalIgnoreCase)
                         || prop.Name.Equals("success", StringComparison.OrdinalIgnoreCase))
                        && prop.Value.ValueKind == JsonValueKind.False)
                    {
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                return false;
            }

            return false;
        }
    }

    private sealed class SimulationExecutionState(
        SecurityScenarioContext context,
        ILogger logger,
        ulong seed,
        TimeSpan timeBudget,
        int maxRequests,
        int maxFlowDepth,
        ResourceValuePool valuePool)
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly HashSet<string> _emittedKeys = new(StringComparer.OrdinalIgnoreCase);
        private int _probesExecuted;

        public SecurityScenarioContext Context { get; } = context;

        public ILogger Logger { get; } = logger;

        public ulong Seed { get; } = seed;

        public int MaxFlowDepth { get; } = maxFlowDepth;

        public ResourceValuePool ValuePool { get; } = valuePool;

        public List<MSecurityFinding> Findings { get; } = [];

        public List<SecurityFlowTranscript> Transcripts { get; } = [];

        public int FlowChainsExecuted { get; set; }

        public bool HaltedByMemoryWatchdog { get; set; }

        public int ProbesExecuted => Volatile.Read(ref _probesExecuted);

        public void IncrementProbes() => Interlocked.Increment(ref _probesExecuted);

        public bool HasBudget(int requiredRequests)
        {
            if (_stopwatch.Elapsed >= timeBudget)
            {
                return false;
            }

            return Volatile.Read(ref _probesExecuted) + requiredRequests <= maxRequests;
        }

        public void AddFindingIfUnique(string dedupKey, MSecurityFinding finding)
        {
            if (_emittedKeys.Add(dedupKey))
            {
                Findings.Add(finding);
            }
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
            state.FlowChainsExecuted);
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
                state.FlowChainsExecuted,
                state.ProbesExecuted,
                state.HaltedByMemoryWatchdog,
                FindingCount = state.Findings.Count,
                TranscriptCount = state.Transcripts.Count,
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
            if (commandProp?.GetValue(value.Value) is System.Data.Common.DbCommand cmd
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
