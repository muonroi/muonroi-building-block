using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module auditing inbound event/queue consumers and domain event handlers
/// (<c>INotificationHandler&lt;T&gt;</c>, MassTransit <c>IConsumer&lt;T&gt;</c>, <c>IMessageHandler&lt;T&gt;</c>,
/// <c>IIntegrationEventHandler&lt;T&gt;</c>, and Kafka/Event handlers) in both ambient-free and
/// tenant-bootstrapped DI scopes with zero third-party package dependencies. Detects poison-pill crashes,
/// second-order SQL taint, and tenant isolation violations (<c>MSEC311</c> / <c>MSEC105</c>), verifies
/// idempotency on duplicate redelivery (<c>MSEC312</c>), and emits explicit <see cref="SecurityAsyncSurfaceRecord"/>
/// telemetry for every discovered consumer.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class EventConsumerSecuritySimulationModule : ISecurityDeepSimulationModule
{
    private const string EventTaintCanary = "__MUONROI_TAINT_event__?__msec_inj=1";
    private const string SeededEntityIdsPropertyKey = "Muonroi.SecurityTesting.SeededEntityIds";
    private const string EnterpriseSeededEntityIdsPropertyKey = "Muonroi.EnterpriseSecurity.SeededEntityIds";

    private static readonly string[] ConsumerInterfaceNames =
    [
        "INotificationHandler`1",
        "IConsumer`1",
        "IMessageHandler`1",
        "IIntegrationEventHandler`1",
        "IEventHandler`1",
        "IDomainEventHandler`1"
    ];

    private static readonly string[] ExcludedNamespacePrefixes =
    [
        "System.",
        "Microsoft.",
        "Muonroi.SecurityTesting",
        "Muonroi.Logging",
        "Muonroi.Governance",
        "Muonroi.Mediator",
        "Muonroi.Messaging",
        "MediatR.",
        "MassTransit.",
        "Swashbuckle.",
        "Npgsql.",
        "Grpc."
    ];

    private static readonly string[] ConsumerMethodNames =
    [
        "Handle",
        "HandleAsync",
        "Consume",
        "ConsumeAsync",
        "ProcessAsync",
        "OnMessageAsync"
    ];

    private static readonly ConcurrentDictionary<Assembly, CachedTenantExtensionMethods> TenantExtensionCache = new();

    private static readonly Regex InsertSchemaTableRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UpdateSchemaTableRegex = new(
        @"\bUPDATE\s+(?:TOP\s*\([^)]*\)\s+)?(?:[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DeleteSchemaTableRegex = new(
        @"\bDELETE\s+(?:TOP\s*\([^)]*\)\s+)?FROM\s+(?:[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MergeSchemaTableRegex = new(
        @"\bMERGE\s+(?:TOP\s*\([^)]*\)\s+)?(?:INTO\s+)?(?:[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplaceSchemaTableRegex = new(
        @"\bREPLACE\s+INTO\s+(?:[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex[] WriteSqlTableRegexes =
    [
        InsertSchemaTableRegex,
        ReplaceSchemaTableRegex,
        MergeSchemaTableRegex,
        UpdateSchemaTableRegex,
        DeleteSchemaTableRegex
    ];

    private static readonly Regex AsyncStateMachineFrameRegex = new(
        @"\.<([^>]+)>d__\d+\.MoveNext\b",
        RegexOptions.Compiled);

    private static readonly Regex StackFrameFileLineRegex = new(
        @"^(?<file>.+):line\s+(?<line>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly MethodInfo? DbContextSetGenericMethod = typeof(DbContext)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .FirstOrDefault(static m => string.Equals(m.Name, nameof(DbContext.Set), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 0);

    private static readonly MethodInfo? AsNoTrackingGenericMethod = typeof(EntityFrameworkQueryableExtensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m => string.Equals(m.Name, nameof(EntityFrameworkQueryableExtensions.AsNoTracking), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 1);

    private static readonly MethodInfo? QueryableTakeGenericMethod = typeof(Queryable)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m => string.Equals(m.Name, nameof(Queryable.Take), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 2
            && m.GetParameters()[1].ParameterType == typeof(int));

    private static readonly JsonSerializerOptions SanitizedPayloadJsonOptions = new()
    {
        WriteIndented = false,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly MuonroiSecurityTestOptions _options;
    private readonly ILogger<EventConsumerSecuritySimulationModule> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EventConsumerSecuritySimulationModule"/> class.
    /// </summary>
    public EventConsumerSecuritySimulationModule(
        MuonroiSecurityTestOptions? options = null,
        ILogger<EventConsumerSecuritySimulationModule>? logger = null)
    {
        _options = options ?? new MuonroiSecurityTestOptions();
        _logger = logger ?? NullLogger<EventConsumerSecuritySimulationModule>.Instance;
    }

    /// <inheritdoc />
    public string Name => "EventConsumerSecuritySimulationModule";

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.EnableEventConsumerSimulation)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        List<ServiceDescriptor> serviceDescriptors = GetServiceDescriptors(context.HostContext);
        List<DiscoveredEventConsumer> consumers = DiscoverConsumers(serviceDescriptors);
        if (consumers.Count == 0)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        _logger.LogInformation(
            "[EventConsumerSecuritySimulationModule] Discovered {Count} inbound event/queue consumer(s) to audit.",
            consumers.Count);

        IConfiguration? config = context.HostContext.Services.GetService<IConfiguration>();
        HashSet<string> multiTenantTables = ScopedEfSqlAuditListener.DiscoverMultiTenantTableNames(context.HostContext.Services);
        WriteSinkRunTracker writeSinkTracker = WriteSinkRunTracker.FromServices(
            context.HostContext.Services,
            _options,
            evaluateWriteOnlySink: false);
        (bool HasDurableBoundedRetry, string Summary) retryPosture = InspectEventBusRetryPosture(
            context.HostContext.Services,
            config,
            serviceDescriptors);
        IReadOnlyDictionary<string, string>? seededEntityIds = await ResolveSeededEntityIdsAsync(
                context,
                config,
                serviceDescriptors,
                writeSinkTracker,
                cancellationToken)
            .ConfigureAwait(false);
        using ScopedEfSqlAuditListener sqlListener = new();

        List<MSecurityFinding> findings = [];
        List<SecurityAsyncSurfaceRecord> surfaceRecords = [];
        List<ExecutedConsumerProbe> executedProbes = [];
        int probesExecuted = 0;

        // Pass 1: Execute all consumer probe deliveries across the host and record SQL shapes into
        // writeSinkTracker before judging PerMessagePipelineWrite / MSEC312 / business-write verdicts.
        foreach (DiscoveredEventConsumer consumer in consumers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"EVENT {consumer.ImplementationType.Name}<{consumer.EventType.Name}>";
            string eventTypeKey = consumer.EventType.FullName ?? consumer.EventType.Name;
            int consumerProbesRun = 0;

            void ObserveDelivery(ConsumerRunResult run, bool isNonValidOrPoisonDelivery, bool isDuplicateDelivery)
            {
                bool succeeded = run.ReachedHandler && run.UnhandledException is null && run.DiResolutionException is null && !run.TimedOut;
                writeSinkTracker.RecordConsumerDelivery(
                    callerKey: endpointId,
                    eventTypeKey: eventTypeKey,
                    succeeded: succeeded,
                    refusedBeforeHandler: !run.ReachedHandler,
                    isNonValidOrPoisonDelivery: isNonValidOrPoisonDelivery,
                    isDuplicateDelivery: isDuplicateDelivery,
                    commands: run.SqlCommands);
            }

            // 1. MSEC311 — Poison-Pill & Taint Resilience in Ambient-Free Scope (No HttpContext, No Tenant Bootstrap)
            probesExecuted++;
            consumerProbesRun++;
            ConsumerRunResult poisonResult = await InvokeConsumerSafelyAsync(
                    context.HostContext,
                    consumer,
                    _ => SynthesizeEventInstance(
                        consumer.EventType,
                        PayloadKind.PoisonPill,
                        tenantId: string.Empty,
                        tenantIdentifier: string.Empty,
                        fixedId: Guid.Empty),
                    fixedMessageId: Guid.NewGuid(),
                    sqlListener,
                    config,
                    serviceDescriptors,
                    bootstrapTenant: false,
                    preferredTenantIdentifier: null,
                    cancellationToken)
                .ConfigureAwait(false);
            ObserveDelivery(poisonResult, isNonValidOrPoisonDelivery: true, isDuplicateDelivery: false);

            // 1b. A5 — Bootstrapped Poison-Pill & SQL Taint Probe (Tenant + IConsumerContextInitializer bootstrapped)
            probesExecuted++;
            consumerProbesRun++;
            ConsumerRunResult bootstrappedPoisonResult = await InvokeConsumerSafelyAsync(
                    context.HostContext,
                    consumer,
                    bootstrapped =>
                    {
                        string poisonTenantId = !string.IsNullOrWhiteSpace(bootstrapped.TenantId)
                            ? bootstrapped.TenantId
                            : context.TenantAId;
                        string poisonTenantIdentifier = !string.IsNullOrWhiteSpace(bootstrapped.TenantIdentifier)
                            ? bootstrapped.TenantIdentifier
                            : poisonTenantId;

                        return SynthesizeEventInstance(
                            consumer.EventType,
                            PayloadKind.PoisonPill,
                            tenantId: poisonTenantId,
                            tenantIdentifier: poisonTenantIdentifier,
                            fixedId: Guid.Empty);
                    },
                    fixedMessageId: Guid.NewGuid(),
                    sqlListener,
                    config,
                    serviceDescriptors,
                    bootstrapTenant: true,
                    preferredTenantIdentifier: context.TenantAId,
                    cancellationToken)
                .ConfigureAwait(false);
            ObserveDelivery(bootstrappedPoisonResult, isNonValidOrPoisonDelivery: true, isDuplicateDelivery: false);

            // 2. MSEC311 (Tenant Isolation) & MSEC312 (Idempotency / Duplicate Redelivery) with Generic Tenant Bootstrap (T10)
            Guid deterministicEventId = Guid.NewGuid();
            object? synthesizedValidPayload = null;
            string? resolvedPrimaryTenantId = null;
            string? resolvedPrimaryTenantIdentifier = null;
            string? resolvedCrossTenantId = null;
            string? resolvedCrossTenantIdentifier = null;

            probesExecuted++;
            consumerProbesRun++;
            ConsumerRunResult delivery1 = await InvokeConsumerSafelyAsync(
                    context.HostContext,
                    consumer,
                    bootstrapped =>
                    {
                        resolvedPrimaryTenantId = !string.IsNullOrWhiteSpace(bootstrapped.TenantId)
                            ? bootstrapped.TenantId
                            : context.TenantAId;
                        resolvedPrimaryTenantIdentifier = !string.IsNullOrWhiteSpace(bootstrapped.TenantIdentifier)
                            ? bootstrapped.TenantIdentifier
                            : resolvedPrimaryTenantId;
                        resolvedCrossTenantId = !string.IsNullOrWhiteSpace(bootstrapped.CrossTenantId)
                            ? bootstrapped.CrossTenantId
                            : (!string.Equals(context.TenantBId, resolvedPrimaryTenantId, StringComparison.OrdinalIgnoreCase)
                                ? context.TenantBId
                                : "tenant-cross-probe");
                        resolvedCrossTenantIdentifier = !string.IsNullOrWhiteSpace(bootstrapped.CrossTenantIdentifier)
                            ? bootstrapped.CrossTenantIdentifier
                            : (!string.Equals(context.TenantBId, resolvedPrimaryTenantIdentifier, StringComparison.OrdinalIgnoreCase)
                                ? context.TenantBId
                                : "tenant-cross-probe");

                        synthesizedValidPayload = SynthesizeEventInstance(
                            consumer.EventType,
                            PayloadKind.ValidSample,
                            tenantId: resolvedPrimaryTenantId,
                            tenantIdentifier: resolvedPrimaryTenantIdentifier,
                            fixedId: deterministicEventId,
                            seededEntityIds: seededEntityIds,
                            userAId: context.UserAId);
                        return synthesizedValidPayload;
                    },
                    deterministicEventId,
                    sqlListener,
                    config,
                    serviceDescriptors,
                    bootstrapTenant: true,
                    preferredTenantIdentifier: context.TenantAId,
                    cancellationToken)
                .ConfigureAwait(false);
            ObserveDelivery(delivery1, isNonValidOrPoisonDelivery: false, isDuplicateDelivery: false);

            bool delivery1SetupFailure = delivery1.DiResolutionException is not null
                || IsDependencyOrTenantSetupException(delivery1.UnhandledException);

            // 3. Execute DuplicateRedelivery in Pass 1 whenever ValidEvent succeeded cleanly and executed any
            // non-NotInModel / non-ConfiguredPassivePattern INSERT or UPDATE, so PerMessagePipelineWrite can
            // observe every delivery of the probe before Pass 2 classifies idempotency and MSEC312.
            bool hasCandidateIdempotencyWrites = delivery1.SqlCommands.Any(cmd =>
                (string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase))
                && writeSinkTracker.ClassifyWrite(endpointId, cmd) is not (WriteSinkPassiveReason.NotInModel or WriteSinkPassiveReason.ConfiguredPassivePattern));

            ConsumerRunResult? delivery2 = null;
            if (!delivery1SetupFailure
                && delivery1.PayloadSynthesized
                && !delivery1.TimedOut
                && delivery1.UnhandledException is null
                && hasCandidateIdempotencyWrites
                && synthesizedValidPayload is not null)
            {
                probesExecuted++;
                consumerProbesRun++;
                delivery2 = await InvokeConsumerSafelyAsync(
                        context.HostContext,
                        consumer,
                        _ => synthesizedValidPayload,
                        deterministicEventId,
                        sqlListener,
                        config,
                        serviceDescriptors,
                        bootstrapTenant: true,
                        preferredTenantIdentifier: resolvedPrimaryTenantIdentifier ?? context.TenantAId,
                        cancellationToken)
                    .ConfigureAwait(false);
                ObserveDelivery(delivery2, isNonValidOrPoisonDelivery: false, isDuplicateDelivery: true);
            }

            // 4. Cross-Tenant Payload Mismatch Probe when Tenant Context was Bootstrapped (T10)
            ConsumerRunResult? crossTenantRun = null;
            if (delivery1.BootstrappedTenant?.IsBootstrapped == true
                && delivery1.DiResolutionException is null
                && !string.IsNullOrWhiteSpace(resolvedCrossTenantId))
            {
                string crossTenantIdValue = resolvedCrossTenantId;
                string crossTenantIdentifierValue = resolvedCrossTenantIdentifier ?? crossTenantIdValue;
                Guid crossEventId = Guid.NewGuid();
                probesExecuted++;
                consumerProbesRun++;
                crossTenantRun = await InvokeConsumerSafelyAsync(
                        context.HostContext,
                        consumer,
                        _ => SynthesizeEventInstance(
                            consumer.EventType,
                            PayloadKind.ValidSample,
                            tenantId: crossTenantIdValue,
                            tenantIdentifier: crossTenantIdentifierValue,
                            fixedId: crossEventId,
                            seededEntityIds: seededEntityIds,
                            userAId: context.UserAId),
                        crossEventId,
                        sqlListener,
                        config,
                        serviceDescriptors,
                        bootstrapTenant: true,
                        preferredTenantIdentifier: resolvedPrimaryTenantIdentifier ?? context.TenantAId,
                        cancellationToken)
                    .ConfigureAwait(false);
                ObserveDelivery(crossTenantRun, isNonValidOrPoisonDelivery: false, isDuplicateDelivery: false);
            }

            executedProbes.Add(new ExecutedConsumerProbe(
                consumer,
                endpointId,
                consumerProbesRun,
                deterministicEventId,
                synthesizedValidPayload,
                delivery1SetupFailure,
                poisonResult,
                bootstrappedPoisonResult,
                delivery1,
                delivery2,
                crossTenantRun));
        }

        // Pass 2: Evaluate all findings, phase outcomes, idempotency verdicts, and surface records
        // against the completed host-wide + per-probe PerMessagePipelineWrite observations.
        foreach (ExecutedConsumerProbe exec in executedProbes)
        {
            DiscoveredEventConsumer consumer = exec.Consumer;
            string endpointId = exec.EndpointId;
            int consumerProbesRun = exec.ConsumerProbesRun;
            Guid deterministicEventId = exec.DeterministicEventId;
            object? synthesizedValidPayload = exec.SynthesizedValidPayload;
            bool delivery1SetupFailure = exec.Delivery1SetupFailure;
            ConsumerRunResult poisonResult = exec.PoisonResult;
            ConsumerRunResult bootstrappedPoisonResult = exec.BootstrappedPoisonResult;
            ConsumerRunResult delivery1 = exec.Delivery1;
            ConsumerRunResult? delivery2 = exec.Delivery2;
            ConsumerRunResult? crossTenantRun = exec.CrossTenantRun;

            int totalSqlReads = 0;
            int totalSqlWrites = 0;
            bool anyReachedHandler = false;
            bool anyPoisonCrash = false;
            bool anyTimeout = false;
            bool anyDiResolutionFailure = false;
            string? ambientExceptionSummary = null;
            string? poisonCrashExceptionSummary = null;
            string? validEventExceptionSummary = null;
            string? firstNonAmbientExceptionSummary = null;
            PendingPoisonCrash? pendingPoisonCrash = null;
            List<string> notes = [];
            List<SecurityAsyncPhaseOutcome> phaseOutcomes = [];

            (int Reads, int Writes) RecordRunTelemetry(ConsumerRunResult run, string phaseLabel)
            {
                (int reads, int writes) = CountSqlOperations(run.SqlCommands, writeSinkTracker, endpointId);
                totalSqlReads += reads;
                totalSqlWrites += writes;

                if (run.ReachedHandler)
                {
                    anyReachedHandler = true;
                }

                bool isAmbientPhase = string.Equals(phaseLabel, "AmbientFreePoisonPill", StringComparison.Ordinal);
                bool isValidPhase = string.Equals(phaseLabel, "ValidEvent", StringComparison.Ordinal);

                string? formatted = null;
                if (run.DiResolutionException is not null)
                {
                    anyDiResolutionFailure = true;
                    formatted = FormatPhaseException(phaseLabel, run.DiResolutionException, config);
                }
                else if (run.TimedOut)
                {
                    anyTimeout = true;
                    formatted = $"{phaseLabel}: Invocation timed out";
                }
                else if (run.UnhandledException is not null)
                {
                    formatted = FormatPhaseException(phaseLabel, run.UnhandledException, config);
                }

                if (formatted is not null)
                {
                    if (isAmbientPhase)
                    {
                        ambientExceptionSummary ??= formatted;
                    }
                    else
                    {
                        firstNonAmbientExceptionSummary ??= formatted;
                        if (isValidPhase)
                        {
                            validEventExceptionSummary = formatted;
                        }
                    }
                }

                return (reads, writes);
            }

            // 1. Evaluate AmbientFreePoisonPill
            (int ambientPoisonReads, int ambientPoisonWrites) = RecordRunTelemetry(poisonResult, "AmbientFreePoisonPill");

            string ambientPhaseOutcome;
            string? ambientPhaseDetails = null;
            if (poisonResult.DiResolutionException is not null)
            {
                ambientPhaseOutcome = "DiFailedWithoutTenant";
                ambientPhaseDetails = FormatRootException(poisonResult.DiResolutionException, config);
                notes.Add("AmbientFreePoisonPill=NotEvaluated(DiFailedWithoutTenant)");
                notes.Add($"AmbientFreeDI=Failed({GetRootException(poisonResult.DiResolutionException).GetType().Name})");
            }
            else if (poisonResult.TimedOut)
            {
                ambientPhaseOutcome = "Timeout";
                ambientPhaseDetails = "Invocation timed out";
            }
            else if (!poisonResult.PayloadSynthesized)
            {
                ambientPhaseOutcome = "NotEvaluated";
                ambientPhaseDetails = "PayloadSynthesisFailed";
            }
            else if (poisonResult.ReachedHandler)
            {
                // Check for raw SQL taint inside consumer execution (MSEC105)
                ObservedSqlCommand? taintedSql = poisonResult.SqlCommands.FirstOrDefault(
                    static cmd => cmd.CommandText.Contains(EventTaintCanary, StringComparison.Ordinal));
                if (taintedSql is not null)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC105,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A05:2025",
                        CweId = "CWE-89",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' interpolated untrusted event payload into raw SQL command on table '{taintedSql.TableName}'.",
                        Evidence = $"Probe=PoisonPillSqlTaint; EventType={consumer.EventType.FullName}; Sql={Truncate(taintedSql.CommandText, 240)}"
                    });
                }

                if (poisonResult.UnhandledException is not null)
                {
                    ambientPhaseDetails = FormatRootException(poisonResult.UnhandledException, config);
                    if (IsUnhandledPoisonPillCrash(poisonResult.UnhandledException)
                        && !poisonResult.TriggeredDownstreamHttpInSandbox)
                    {
                        anyPoisonCrash = true;
                        poisonCrashExceptionSummary ??= FormatPhaseException("AmbientFreePoisonPill", poisonResult.UnhandledException, config);
                        ambientPhaseOutcome = "Crashed";
                        pendingPoisonCrash ??= new PendingPoisonCrash("PoisonPill", poisonResult, poisonResult.UnhandledException);
                    }
                    else if (IsDependencyOrTenantSetupException(poisonResult.UnhandledException))
                    {
                        ambientPhaseOutcome = "DiFailedWithoutTenant";
                        notes.Add("AmbientFreePoisonPill=NotEvaluated(DiFailedWithoutTenant)");
                    }
                    else
                    {
                        ambientPhaseOutcome = "Rejected";
                    }
                }
                else
                {
                    ambientPhaseOutcome = "Completed";
                    if (taintedSql is not null)
                    {
                        ambientPhaseDetails = $"SqlTaintDetected({taintedSql.TableName})";
                    }
                }
            }
            else
            {
                ambientPhaseOutcome = "NotEvaluated";
            }

            ambientPhaseDetails = AppendWriteTablesDetail(ambientPhaseDetails, ambientPoisonWrites, poisonResult.SqlCommands, writeSinkTracker, endpointId);

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                "AmbientFreePoisonPill",
                ambientPhaseOutcome,
                ambientPoisonReads,
                ambientPoisonWrites,
                ambientPhaseDetails));

            // 1b. Evaluate BootstrappedPoisonPill
            (int bsPoisonReads, int bsPoisonWrites) = RecordRunTelemetry(bootstrappedPoisonResult, "BootstrappedPoisonPill");

            string bsPoisonOutcome;
            string? bsPoisonDetails = null;
            if (bootstrappedPoisonResult.DiResolutionException is not null)
            {
                bsPoisonOutcome = "InvalidProbeSetup";
                bsPoisonDetails = FormatRootException(bootstrappedPoisonResult.DiResolutionException, config);
            }
            else if (bootstrappedPoisonResult.TimedOut)
            {
                bsPoisonOutcome = "Timeout";
                bsPoisonDetails = "Invocation timed out";
            }
            else if (!bootstrappedPoisonResult.PayloadSynthesized)
            {
                bsPoisonOutcome = "NotEvaluated";
                bsPoisonDetails = "PayloadSynthesisFailed";
            }
            else if (bootstrappedPoisonResult.ReachedHandler)
            {
                ObservedSqlCommand? bootstrappedTaintedSql = bootstrappedPoisonResult.SqlCommands.FirstOrDefault(
                    static cmd => cmd.CommandText.Contains(EventTaintCanary, StringComparison.Ordinal));
                if (bootstrappedTaintedSql is not null
                    && !findings.Any(f => string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) && f.RuleId == MSecurityRuleIds.MSEC105))
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC105,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A05:2025",
                        CweId = "CWE-89",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' interpolated untrusted event payload into raw SQL command on table '{bootstrappedTaintedSql.TableName}'.",
                        Evidence = $"Probe=BootstrappedPoisonPillSqlTaint; EventType={consumer.EventType.FullName}; Sql={Truncate(bootstrappedTaintedSql.CommandText, 240)}"
                    });
                }

                if (bootstrappedPoisonResult.UnhandledException is not null)
                {
                    bsPoisonDetails = FormatRootException(bootstrappedPoisonResult.UnhandledException, config);
                    if (IsUnhandledPoisonPillCrash(bootstrappedPoisonResult.UnhandledException)
                        && !bootstrappedPoisonResult.TriggeredDownstreamHttpInSandbox)
                    {
                        anyPoisonCrash = true;
                        poisonCrashExceptionSummary ??= FormatPhaseException("BootstrappedPoisonPill", bootstrappedPoisonResult.UnhandledException, config);
                        bsPoisonOutcome = "Crashed";
                        pendingPoisonCrash ??= new PendingPoisonCrash("BootstrappedPoisonPill", bootstrappedPoisonResult, bootstrappedPoisonResult.UnhandledException);
                    }
                    else if (IsDependencyOrTenantSetupException(bootstrappedPoisonResult.UnhandledException))
                    {
                        bsPoisonOutcome = "InvalidProbeSetup";
                    }
                    else if (bsPoisonReads == 0
                        && bsPoisonWrites == 0
                        && IsTenantGuardException(bootstrappedPoisonResult.UnhandledException, out Exception rootEx))
                    {
                        bsPoisonOutcome = "NotEvaluated";
                        bsPoisonDetails = $"TenantGuardBeforeSql: {rootEx.GetType().Name}: {Truncate(rootEx.Message, 140)}";
                        notes.Add("BootstrappedPoisonPill=NotEvaluated(TenantGuardBeforeSql)");
                    }
                    else
                    {
                        bsPoisonOutcome = "Rejected";
                    }
                }
                else
                {
                    bsPoisonOutcome = "Completed";
                    if (bootstrappedTaintedSql is not null)
                    {
                        bsPoisonDetails = $"SqlTaintDetected({bootstrappedTaintedSql.TableName})";
                    }
                }
            }
            else
            {
                bsPoisonOutcome = "NotEvaluated";
            }

            bsPoisonDetails = AppendWriteTablesDetail(bsPoisonDetails, bsPoisonWrites, bootstrappedPoisonResult.SqlCommands, writeSinkTracker, endpointId);

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                "BootstrappedPoisonPill",
                bsPoisonOutcome,
                bsPoisonReads,
                bsPoisonWrites,
                bsPoisonDetails));

            // 2. Evaluate ValidEvent
            (int validReads, int validWrites) = RecordRunTelemetry(delivery1, "ValidEvent");

            if (delivery1.BootstrappedTenant?.IsBootstrapped == true)
            {
                notes.Add($"TenantBootstrap={delivery1.BootstrappedTenant.Mechanism}({delivery1.BootstrappedTenant.TenantIdentifier ?? delivery1.BootstrappedTenant.TenantId})");
            }

            if (!string.IsNullOrWhiteSpace(delivery1.InboundMessageMechanism))
            {
                notes.Add($"InboundMessageBootstrap={delivery1.InboundMessageMechanism}");
            }

            bool validEventCrashed = delivery1.PayloadSynthesized
                && delivery1.ReachedHandler
                && delivery1.UnhandledException is not null
                && IsUnhandledPoisonPillCrash(delivery1.UnhandledException)
                && !delivery1.TriggeredDownstreamHttpInSandbox;

            if ((pendingPoisonCrash is not null || validEventCrashed)
                && !findings.Any(f => string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) && f.RuleId == MSecurityRuleIds.MSEC311))
            {
                bool fromPoisonProbe = pendingPoisonCrash is not null;
                string probeName = pendingPoisonCrash?.ProbeName ?? "AmbientFreeValidEvent";
                ConsumerRunResult crashRun = pendingPoisonCrash?.Run ?? delivery1;
                Exception crashException = pendingPoisonCrash?.Exception
                    ?? delivery1.UnhandledException
                    ?? new InvalidOperationException("Unhandled consumer crash.");
                Exception rootCrashEx = GetRootException(crashException);
                Exception displayEx = IsUnhandledPoisonPillCrash(crashException) ? crashException : rootCrashEx;

                if (validEventCrashed && delivery1.UnhandledException is not null)
                {
                    anyPoisonCrash = true;
                    poisonCrashExceptionSummary ??= FormatPhaseException("ValidEvent", delivery1.UnhandledException, config);
                }

                string topFrame = ExtractTopApplicationStackFrame(crashException);
                IReadOnlyList<string> nullFields = CollectNullNullableReferenceProperties(crashRun.SynthesizedPayload);
                string nullFieldsText = nullFields.Count > 0 ? string.Join(",", nullFields) : "none";
                string payloadJson = SerializeSanitizedEventPayload(crashRun.SynthesizedPayload);
                string headersText = FormatHeadersForEvidence(crashRun.CapturedHeaders);

                MSecuritySeverity crashSeverity;
                string crashMessage;
                string transportScopeEvidence;
                if (consumer.IsInProcessNotificationHandler && (!retryPosture.HasDurableBoundedRetry || validEventCrashed))
                {
                    // Precision Class 3: In-process notification / domain-event handlers (not broker/queue consumers)
                    // throwing on synthetic payloads are not attacker-reachable over the wire -> cap at Low.
                    crashSeverity = MSecuritySeverity.Low;
                    transportScopeEvidence = "TransportScope=InProcessNotificationHandler; NotAttackerReachableOverWire=True; ";
                    crashMessage = $"In-process notification handler '{consumer.ImplementationType.Name}' threw unhandled {displayEx.GetType().Name} on synthetic event payload at {topFrame} (in-process handler is not directly reachable over the wire; capped at Low quality/resilience note).";
                }
                else if (validEventCrashed)
                {
                    crashSeverity = MSecuritySeverity.High;
                    transportScopeEvidence = "TransportScope=BrokerConsumer; ";
                    crashMessage = fromPoisonProbe
                        ? $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {displayEx.GetType().Name} on both poison-pill and valid event payloads at {topFrame} ({retryPosture.Summary})."
                        : $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {displayEx.GetType().Name} on valid event payload at {topFrame} ({retryPosture.Summary}).";
                }
                else if (retryPosture.HasDurableBoundedRetry)
                {
                    crashSeverity = MSecuritySeverity.Low;
                    transportScopeEvidence = "TransportScope=BrokerConsumer; ";
                    crashMessage = $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {displayEx.GetType().Name} on contract-nullable/poison payload at {topFrame} (valid events succeed; configured {retryPosture.Summary} indicates durable bounded-retry handling rather than unbounded broker partition stall).";
                }
                else
                {
                    crashSeverity = MSecuritySeverity.Medium;
                    transportScopeEvidence = "TransportScope=BrokerConsumer; ";
                    crashMessage = $"Event consumer '{consumer.ImplementationType.Name}' threw unhandled {displayEx.GetType().Name} on contract-nullable/poison payload at {topFrame} (valid events succeed; {retryPosture.Summary} — unbounded broker retry/DLQ risk if no retry cap is configured).";
                }

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC311,
                    Severity = crashSeverity,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = endpointId,
                    LocationType = consumer.ImplementationType.FullName,
                    LocationMember = consumer.InvokeMethod.Name,
                    IsRuntimeFinding = true,
                    Message = crashMessage,
                    Evidence = $"{transportScopeEvidence}Probe={probeName}; EventType={consumer.EventType.FullName}; TopAppFrame={topFrame}; NullContractFields={nullFieldsText}; BusRetryPolicy={retryPosture.Summary}; Headers=[{headersText}]; PayloadJson={payloadJson}; Exception={displayEx.GetType().FullName}: {Truncate(displayEx.Message, 220)}"
                });
            }

            if (delivery1.PayloadSynthesized && delivery1.ReachedHandler)
            {
                // Check unscoped cross-tenant UPDATE/DELETE on multi-tenant tables
                ObservedSqlCommand? unscopedTenantMutation = delivery1.SqlCommands.FirstOrDefault(cmd =>
                    (string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                    && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                    && multiTenantTables.Contains(cmd.TableName)
                    && !cmd.HasTenantPredicate);

                if (unscopedTenantMutation is not null)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC311,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-284",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' executed {unscopedTenantMutation.Operation} on multi-tenant table '{unscopedTenantMutation.TableName}' without a TenantId predicate in an ambient-free scope.",
                        Evidence = $"Probe=TenantIsolation; EventType={consumer.EventType.FullName}; Table={unscopedTenantMutation.TableName}; Sql={Truncate(unscopedTenantMutation.CommandText, 220)}"
                    });
                }
            }

            string validPhaseOutcome;
            string? validPhaseDetails = null;
            bool validHasBusinessWrites = false;
            bool validInfraBusWritesOnly = false;
            List<WriteSinkPassiveReason> validPassiveReasons = [];
            if (delivery1SetupFailure)
            {
                validPhaseOutcome = "InvalidProbeSetup";
                Exception? setupEx = delivery1.DiResolutionException ?? delivery1.UnhandledException;
                validPhaseDetails = setupEx is not null ? FormatRootException(setupEx, config) : null;
            }
            else if (delivery1.TimedOut)
            {
                validPhaseOutcome = "Timeout";
                validPhaseDetails = "Invocation timed out";
            }
            else if (!delivery1.PayloadSynthesized)
            {
                validPhaseOutcome = "NotEvaluated";
                validPhaseDetails = "PayloadSynthesisFailed";
            }
            else if (delivery1.UnhandledException is not null)
            {
                validPhaseDetails = FormatRootException(delivery1.UnhandledException, config);
                if (IsUnhandledPoisonPillCrash(delivery1.UnhandledException)
                    && !delivery1.TriggeredDownstreamHttpInSandbox)
                {
                    validPhaseOutcome = "Crashed";
                }
                else if (validWrites == 0)
                {
                    validPhaseOutcome = "FailedBeforeBusinessLogic";
                }
                else
                {
                    validPhaseOutcome = "Crashed";
                }
            }
            else if (delivery1.ReachedHandler)
            {
                (IReadOnlyList<string> validAllTables, List<string> validBusinessTables, List<string> validInfraTables, validPassiveReasons) =
                    PartitionWriteTables(delivery1.SqlCommands, writeSinkTracker, endpointId);
                validHasBusinessWrites = validBusinessTables.Count > 0;
                validInfraBusWritesOnly = validAllTables.Count > 0
                    && validBusinessTables.Count == 0
                    && validInfraTables.Count > 0;

                if (validWrites > 0)
                {
                    validPhaseOutcome = "Completed";
                    if (validInfraBusWritesOnly)
                    {
                        notes.Add("BusinessEffect=InfraBusWritesOnly");
                    }
                }
                else
                {
                    validPhaseOutcome = "CompletedNoBusinessEffect";
                    if (validInfraBusWritesOnly)
                    {
                        notes.Add("BusinessEffect=InfraBusWritesOnly");
                    }
                    else
                    {
                        validPhaseDetails = "NoSqlWrites";
                        notes.Add("BusinessEffect=NoSqlWrites");
                    }
                }

                if (validPassiveReasons.Count > 0)
                {
                    notes.Add($"PassiveReason={WriteSinkRunTracker.FormatPassiveReasons(validPassiveReasons)}");
                }
            }
            else
            {
                validPhaseOutcome = "NotEvaluated";
            }

            validPhaseDetails = AppendWriteTablesDetail(validPhaseDetails, validWrites, delivery1.SqlCommands, writeSinkTracker, endpointId);

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                "ValidEvent",
                validPhaseOutcome,
                validReads,
                validWrites,
                validPhaseDetails));

            // 3. MSEC312 — Replay / Duplicate Delivery Idempotency Verification (T21 + Gate item 5 PerMessagePipelineWrite)
            // Judge idempotency strictly on substantive (non-passive) business INSERT and UPDATE mutations;
            // PerMessagePipelineWrite / NotInModel / ConfiguredPassivePattern writes never count for MSEC312.
            List<string> firstBusinessMutations = delivery1.SqlCommands
                .Where(cmd => (string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase))
                    && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None)
                .Select(static cmd => cmd.TableName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string? idempotencyScopeTag = validHasBusinessWrites
                ? "IdempotencyScope=BusinessWrites"
                : validInfraBusWritesOnly
                    ? "IdempotencyScope=InfraBusOnly"
                    : null;

            string dupPhaseOutcome;
            int dupPhaseReads = 0;
            int dupPhaseWrites = 0;
            string? dupPhaseDetails = null;
            IReadOnlyList<ObservedSqlCommand> dupSqlCommands = [];

            if (delivery1SetupFailure)
            {
                notes.Add("Idempotency=NotEvaluated(InvalidProbeSetup)");
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = "InvalidProbeSetup";
            }
            else if (!delivery1.PayloadSynthesized)
            {
                notes.Add("Idempotency=NotEvaluated(PayloadSynthesisFailed)");
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = "PayloadSynthesisFailed";
            }
            else if (delivery1.TimedOut)
            {
                notes.Add("Idempotency=NotEvaluated(TimeoutOnRun1)");
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = "TimeoutOnRun1";
            }
            else if (delivery1.UnhandledException is not null)
            {
                notes.Add($"Idempotency=NotEvaluated(ExceptionOnRun1:{delivery1.UnhandledException.GetType().Name})");
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = $"ExceptionOnRun1:{delivery1.UnhandledException.GetType().Name}";
            }
            else if (firstBusinessMutations.Count == 0)
            {
                notes.Add("Idempotency=NotEvaluated(NoSqlWritesOnRun1)");
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = "NoSqlWritesOnRun1";
                if (delivery2 is not null)
                {
                    (dupPhaseReads, dupPhaseWrites) = RecordRunTelemetry(delivery2, "DuplicateRedelivery");
                    dupSqlCommands = delivery2.SqlCommands;
                }

                if (validInfraBusWritesOnly)
                {
                    notes.Add("IdempotencyScope=InfraBusOnly");
                    dupPhaseDetails = $"{dupPhaseDetails}; IdempotencyScope=InfraBusOnly";
                }
            }
            else if (delivery2 is not null && synthesizedValidPayload is not null)
            {
                (dupPhaseReads, dupPhaseWrites) = RecordRunTelemetry(delivery2, "DuplicateRedelivery");
                dupSqlCommands = delivery2.SqlCommands;

                List<string> duplicateBusinessMutations = delivery2.SqlCommands
                    .Where(cmd => (string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase))
                        && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                        && firstBusinessMutations.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase))
                    .Select(static cmd => cmd.TableName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (delivery2.UnhandledException is null && !delivery2.TimedOut && duplicateBusinessMutations.Count > 0)
                {
                    bool hasDuplicateInsert = delivery2.SqlCommands.Any(cmd =>
                        string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                        && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                        && duplicateBusinessMutations.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase));
                    bool hasDuplicateUpdate = delivery2.SqlCommands.Any(cmd =>
                        string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                        && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                        && duplicateBusinessMutations.Contains(cmd.TableName, StringComparer.OrdinalIgnoreCase));
                    string mutationLabel = hasDuplicateInsert && hasDuplicateUpdate
                        ? "INSERT/UPDATE"
                        : hasDuplicateInsert
                            ? "INSERT"
                            : "UPDATE";

                    notes.Add(hasDuplicateInsert ? "Idempotency=FailedDuplicateInsert" : "Idempotency=FailedDuplicateUpdate");
                    dupPhaseOutcome = "IdempotencyViolation";
                    dupPhaseDetails = $"{(hasDuplicateInsert ? "DuplicateInserts" : "DuplicateUpdates")}={string.Join(",", duplicateBusinessMutations)}";
                    if (!string.IsNullOrWhiteSpace(idempotencyScopeTag))
                    {
                        notes.Add(idempotencyScopeTag);
                        dupPhaseDetails = $"{dupPhaseDetails}; {idempotencyScopeTag}";
                    }

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC312,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API10:2023",
                        OwaspTop10Category = "A04:2025",
                        CweId = "CWE-841",
                        EndpointId = endpointId,
                        LocationType = consumer.ImplementationType.FullName,
                        LocationMember = consumer.InvokeMethod.Name,
                        IsRuntimeFinding = true,
                        Message = $"Event consumer '{consumer.ImplementationType.Name}' is NOT idempotent: redelivering the exact same event (EventId={deterministicEventId:D}) executed duplicate {mutationLabel} mutation(s) into [{string.Join(", ", duplicateBusinessMutations)}].",
                        Evidence = $"Probe=DuplicateRedelivery; EventId={deterministicEventId:D}; EventType={consumer.EventType.FullName}; FirstDeliveryInserts={firstBusinessMutations.Count}; SecondDeliveryInserts={duplicateBusinessMutations.Count}; Tables={string.Join(",", duplicateBusinessMutations)}"
                    });
                }
                else if (delivery2.UnhandledException is null && !delivery2.TimedOut && delivery2.DiResolutionException is null)
                {
                    notes.Add("Idempotency=Verified");
                    dupPhaseOutcome = "IdempotencyVerified";
                    if (!string.IsNullOrWhiteSpace(idempotencyScopeTag))
                    {
                        notes.Add(idempotencyScopeTag);
                        dupPhaseDetails = string.IsNullOrWhiteSpace(dupPhaseDetails)
                            ? idempotencyScopeTag
                            : $"{dupPhaseDetails}; {idempotencyScopeTag}";
                    }
                }
                else
                {
                    string reason = delivery2.TimedOut
                        ? "Timeout"
                        : (delivery2.DiResolutionException ?? delivery2.UnhandledException)?.GetType().Name ?? "Error";
                    notes.Add($"Idempotency=NotEvaluated(Run2:{reason})");
                    dupPhaseOutcome = "NotEvaluated";
                    dupPhaseDetails = $"Run2:{reason}";
                }
            }
            else
            {
                dupPhaseOutcome = "NotEvaluated";
                dupPhaseDetails = "PayloadSynthesisFailed";
            }

            dupPhaseDetails = AppendWriteTablesDetail(dupPhaseDetails, dupPhaseWrites, dupSqlCommands, writeSinkTracker, endpointId);

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                "DuplicateRedelivery",
                dupPhaseOutcome,
                dupPhaseReads,
                dupPhaseWrites,
                dupPhaseDetails));

            // 4. Evaluate Cross-Tenant Payload Mismatch Probe
            string crossPhaseOutcome = "NotEvaluated";
            int crossPhaseReads = 0;
            int crossPhaseWrites = 0;
            string? crossPhaseDetails = "TenantNotBootstrappedOrNoCrossTenant";
            IReadOnlyList<ObservedSqlCommand> crossSqlCommands = [];

            if (crossTenantRun is not null)
            {
                (crossPhaseReads, crossPhaseWrites) = RecordRunTelemetry(crossTenantRun, "CrossTenantPayload");
                crossSqlCommands = crossTenantRun.SqlCommands;

                if (crossTenantRun.ReachedHandler)
                {
                    ObservedSqlCommand? crossUnscopedMutation = crossTenantRun.SqlCommands.FirstOrDefault(cmd =>
                        (string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                        && writeSinkTracker.ClassifyWrite(endpointId, cmd) == WriteSinkPassiveReason.None
                        && multiTenantTables.Contains(cmd.TableName)
                        && !cmd.HasTenantPredicate);

                    if (crossUnscopedMutation is not null
                        && !findings.Any(f => string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) && f.RuleId == MSecurityRuleIds.MSEC311))
                    {
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC311,
                            Severity = MSecuritySeverity.High,
                            OwaspApiCategory = "API1:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-284",
                            EndpointId = endpointId,
                            LocationType = consumer.ImplementationType.FullName,
                            LocationMember = consumer.InvokeMethod.Name,
                            IsRuntimeFinding = true,
                            Message = $"Event consumer '{consumer.ImplementationType.Name}' executed {crossUnscopedMutation.Operation} on multi-tenant table '{crossUnscopedMutation.TableName}' without a TenantId predicate during cross-tenant payload probe.",
                            Evidence = $"Probe=CrossTenantPayload; EventType={consumer.EventType.FullName}; Table={crossUnscopedMutation.TableName}; Sql={Truncate(crossUnscopedMutation.CommandText, 220)}"
                        });
                    }

                    if (crossTenantRun.UnhandledException is not null)
                    {
                        crossPhaseOutcome = "Rejected";
                        crossPhaseDetails = FormatRootException(crossTenantRun.UnhandledException, config);
                        notes.Add($"CrossTenantProbe=Rejected({crossTenantRun.UnhandledException.GetType().Name})");
                    }
                    else
                    {
                        crossPhaseOutcome = "Completed";
                        crossPhaseDetails = $"SqlWrites={crossPhaseWrites}";
                        notes.Add($"CrossTenantProbe=Completed(SqlWrites={crossPhaseWrites})");
                    }
                }
                else if (crossTenantRun.TimedOut)
                {
                    crossPhaseOutcome = "NotEvaluated";
                    crossPhaseDetails = "Timeout";
                }
                else
                {
                    crossPhaseOutcome = "NotEvaluated";
                    crossPhaseDetails = crossTenantRun.DiResolutionException is not null
                        ? FormatRootException(crossTenantRun.DiResolutionException, config)
                        : "DidNotReachHandler";
                }
            }

            crossPhaseDetails = AppendWriteTablesDetail(crossPhaseDetails, crossPhaseWrites, crossSqlCommands, writeSinkTracker, endpointId);

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                "CrossTenantProbe",
                crossPhaseOutcome,
                crossPhaseReads,
                crossPhaseWrites,
                crossPhaseDetails));

            // Compute canonical surface status (T11 / Z4 / A6)
            string status;
            if (anyPoisonCrash)
            {
                status = "Crashed";
            }
            else if (delivery1SetupFailure)
            {
                status = "InvalidProbeSetup";
            }
            else if (delivery1.TimedOut || (anyTimeout && !delivery1.ReachedHandler))
            {
                status = "Timeout";
            }
            else if (delivery1.ReachedHandler && delivery1.UnhandledException is not null && validWrites == 0)
            {
                status = "HandlerFailedBeforeBusinessLogic";
            }
            else if (delivery1.ReachedHandler && (delivery1.UnhandledException is null || validWrites > 0))
            {
                // Keep top-level Status = "ReachedHandler" for backward compatibility with existing suites;
                // zero-write business-effect distinction is recorded in PhaseOutcomes ("CompletedNoBusinessEffect")
                // and Notes ("BusinessEffect=NoSqlWrites").
                status = "ReachedHandler";
            }
            else if (anyDiResolutionFailure)
            {
                status = "InvalidProbeSetup";
            }
            else if (anyReachedHandler)
            {
                status = "ReachedHandler";
            }
            else
            {
                status = "NotEvaluated";
            }

            // Separate ExceptionSummary: do not let an expected fail-closed AmbientFreePoisonPill DI failure
            // pollute ExceptionSummary when ValidEvent succeeded cleanly.
            bool validEventSucceededCleanly = delivery1.ReachedHandler
                && delivery1.DiResolutionException is null
                && delivery1.UnhandledException is null
                && !delivery1.TimedOut;

            string? effectiveExceptionSummary = validEventSucceededCleanly
                ? (anyPoisonCrash ? poisonCrashExceptionSummary : null)
                : (validEventExceptionSummary ?? poisonCrashExceptionSummary ?? firstNonAmbientExceptionSummary ?? ambientExceptionSummary);

            surfaceRecords.Add(new SecurityAsyncSurfaceRecord
            {
                SurfaceKind = "EventConsumer",
                ServiceName = consumer.ImplementationType.Name,
                MemberName = $"{consumer.InvokeMethod.Name}({consumer.EventType.Name})",
                Target = endpointId,
                Status = status,
                ProbesRun = consumerProbesRun,
                ObservedSqlReads = totalSqlReads,
                ObservedSqlWrites = totalSqlWrites,
                ExceptionSummary = effectiveExceptionSummary,
                Notes = notes.Count > 0 ? string.Join("; ", notes) : null,
                PhaseOutcomes = phaseOutcomes.AsReadOnly()
            });
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            SurfaceRecords = surfaceRecords
        };
    }

    private sealed record ExecutedConsumerProbe(
        DiscoveredEventConsumer Consumer,
        string EndpointId,
        int ConsumerProbesRun,
        Guid DeterministicEventId,
        object? SynthesizedValidPayload,
        bool Delivery1SetupFailure,
        ConsumerRunResult PoisonResult,
        ConsumerRunResult BootstrappedPoisonResult,
        ConsumerRunResult Delivery1,
        ConsumerRunResult? Delivery2,
        ConsumerRunResult? CrossTenantRun);

    internal static bool IsDependencyOrTenantSetupException(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        Queue<Exception> queue = new();
        queue.Enqueue(exception);
        int inspected = 0;

        while (queue.Count > 0 && inspected++ < 16)
        {
            Exception current = queue.Dequeue();
            string typeName = current.GetType().Name;
            if (typeName.Contains("DependencyResolution", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("InvalidConfig", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string msg = current.Message ?? string.Empty;
            if (msg.Contains("connection string is missing", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("missing for tenant", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("tenant 'Unknown'", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("Unable to resolve service for type", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("NO_MESSAGE", StringComparison.OrdinalIgnoreCase)
                || RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(null, msg, out _)
                || RuntimeFailureClassifier.TryDetectServiceRegistrationGap(null, $"{current.GetType().FullName}: {msg}", null, out _, out _))
            {
                return true;
            }

            if (current is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return false;
    }

    /// <summary>
    /// Generically bootstraps multi-tenant and work-context services inside a fresh DI scope using pure-BCL reflection
    /// (zero vendor or framework compile-time dependencies) so multi-tenant scoped consumers and hubs can resolve
    /// tenant-aware <see cref="DbContext"/> / connection factories and execute real handler logic.
    /// </summary>
    internal static async Task<BootstrappedTenantScope> TryBootstrapTenantContextInScopeAsync(
        IServiceProvider scopeServices,
        IConfiguration? config,
        string? preferredTenantIdentifier,
        CancellationToken ct,
        IEnumerable<ServiceDescriptor>? serviceDescriptors = null)
    {
        List<ServiceDescriptor> descriptors = serviceDescriptors?.ToList() ?? [];
        ResolvedTenantCandidate candidate = await ResolveTenantCandidateInScopeAsync(
                scopeServices,
                config,
                preferredTenantIdentifier,
                ct,
                descriptors)
            .ConfigureAwait(false);
        return ApplyResolvedTenantSynchronouslyInScope(scopeServices, candidate, descriptors);
    }

    private sealed record ResolvedTenantCandidate(
        object? ResolvedTenantInfo,
        string? EffectiveTenantId,
        string? EffectiveTenantIdentifier,
        string? EffectiveCrossTenantId,
        string? EffectiveCrossTenantIdentifier,
        List<string> Mechanisms);

    private static async Task<ResolvedTenantCandidate> ResolveTenantCandidateInScopeAsync(
        IServiceProvider scopeServices,
        IConfiguration? config,
        string? preferredTenantIdentifier,
        CancellationToken ct,
        List<ServiceDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(scopeServices);

        List<ConfiguredTenantEntry> configTenants = ExtractConfiguredTenants(config);

        object? resolvedTenantInfo = null;
        string? storeTenantId = null;
        string? storeTenantIdentifier = null;
        string? crossTenantId = null;
        string? crossTenantIdentifier = null;
        List<string> mechanisms = [];

        ConfiguredTenantEntry? primaryConfig = SelectPreferredConfigTenant(configTenants, preferredTenantIdentifier);
        ConfiguredTenantEntry? secondaryConfig = configTenants.FirstOrDefault(t =>
            primaryConfig is not null && !AreSameTenant(t, primaryConfig));

        // Pattern B Step 1A: Try generic ResolveTenantAsync(IServiceProvider, string) extension methods across all loaded assemblies
        // using configured tenant identifiers first (e.g. MultiTenancy:*:Tenants:0:Identifier) before falling back to preferredTenantIdentifier.
        string[] candidateIdentifiers = new[]
            {
                primaryConfig?.Identifier,
                primaryConfig?.Id,
                preferredTenantIdentifier
            }
            .OfType<string>()
            .Select(static s => s.Trim())
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (string candidateIdentifier in candidateIdentifiers)
        {
            object? resolvedViaExtension = await TryInvokeResolveTenantAsync(scopeServices, candidateIdentifier, ct)
                .ConfigureAwait(false);
            if (resolvedViaExtension is not null)
            {
                resolvedTenantInfo = resolvedViaExtension;
                (storeTenantId, storeTenantIdentifier) = ExtractTenantIdentity(resolvedTenantInfo);
                mechanisms.Add("ResolveTenantAsync");

                // Optionally resolve secondary configured tenant identity (without applying it) for cross-tenant payload probing.
                string? secondaryIdentifier = FirstNonEmpty(secondaryConfig?.Identifier, secondaryConfig?.Id);
                if (!string.IsNullOrWhiteSpace(secondaryIdentifier))
                {
                    object? crossObj = await TryInvokeResolveTenantAsync(scopeServices, secondaryIdentifier, ct)
                        .ConfigureAwait(false);
                    if (crossObj is not null)
                    {
                        (crossTenantId, crossTenantIdentifier) = ExtractTenantIdentity(crossObj);
                    }
                }

                break;
            }
        }

        // Pattern B Step 1B: Discover generic *MultiTenantStore* / *TenantStore* and fetch a configured tenant object
        if (resolvedTenantInfo is null)
        {
            foreach (ServiceDescriptor desc in descriptors)
            {
                if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition)
                {
                    continue;
                }

                string serviceName = desc.ServiceType.Name;
                if (!serviceName.Contains("TenantStore", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsSystemOrMicrosoftType(desc.ServiceType))
                {
                    continue;
                }

                try
                {
                    object? store = scopeServices.GetService(desc.ServiceType);
                    if (store is null)
                    {
                        continue;
                    }

                    string? lookupIdentifier = FirstNonEmpty(primaryConfig?.Identifier, primaryConfig?.Id, preferredTenantIdentifier);
                    List<object> storeTenants = await QueryTenantStoreAsync(
                            store,
                            desc.ServiceType,
                            lookupIdentifier,
                            ct)
                        .ConfigureAwait(false);

                    if (storeTenants.Count > 0)
                    {
                        resolvedTenantInfo = SelectPreferredTenantObject(storeTenants, lookupIdentifier);

                        if (resolvedTenantInfo is not null)
                        {
                            (storeTenantId, storeTenantIdentifier) = ExtractTenantIdentity(resolvedTenantInfo);
                            object? crossObj = storeTenants.FirstOrDefault(candidate =>
                            {
                                if (ReferenceEquals(candidate, resolvedTenantInfo))
                                {
                                    return false;
                                }

                                (string? cid, string? cident) = ExtractTenantIdentity(candidate);
                                return !string.Equals(cid, storeTenantId, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(cident, storeTenantIdentifier, StringComparison.OrdinalIgnoreCase);
                            });

                            if (crossObj is not null)
                            {
                                (crossTenantId, crossTenantIdentifier) = ExtractTenantIdentity(crossObj);
                            }

                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Failed querying tenant store '{StoreType}': {Message}",
                        desc.ServiceType.FullName,
                        ex.Message);
                }
            }
        }

        string? effectiveTenantId = FirstNonEmpty(
            storeTenantId,
            primaryConfig?.Id,
            storeTenantIdentifier,
            primaryConfig?.Identifier,
            preferredTenantIdentifier);

        string? effectiveTenantIdentifier = FirstNonEmpty(
            storeTenantIdentifier,
            primaryConfig?.Identifier,
            storeTenantId,
            primaryConfig?.Id,
            preferredTenantIdentifier);

        string? effectiveCrossTenantId = FirstNonEmpty(crossTenantId, secondaryConfig?.Id, crossTenantIdentifier, secondaryConfig?.Identifier);
        string? effectiveCrossTenantIdentifier = FirstNonEmpty(crossTenantIdentifier, secondaryConfig?.Identifier, crossTenantId, secondaryConfig?.Id);

        return new ResolvedTenantCandidate(
            ResolvedTenantInfo: resolvedTenantInfo,
            EffectiveTenantId: effectiveTenantId,
            EffectiveTenantIdentifier: effectiveTenantIdentifier,
            EffectiveCrossTenantId: effectiveCrossTenantId,
            EffectiveCrossTenantIdentifier: effectiveCrossTenantIdentifier,
            Mechanisms: mechanisms);
    }

    /// <summary>
    /// Applies the resolved tenant object synchronously inside the caller's <see cref="ExecutionContext"/> so any
    /// <see cref="AsyncLocal{T}"/>-backed multi-tenant accessors (such as Finbuckle / TCIS <c>IMultiTenantContextAccessor</c>)
    /// are NOT reverted when an <see langword="async"/> helper method returns.
    /// </summary>
    private static BootstrappedTenantScope ApplyResolvedTenantSynchronouslyInScope(
        IServiceProvider scopeServices,
        ResolvedTenantCandidate candidate,
        IReadOnlyList<ServiceDescriptor> descriptors)
    {
        object? resolvedTenantInfo = candidate.ResolvedTenantInfo;
        string? effectiveTenantId = candidate.EffectiveTenantId;
        string? effectiveTenantIdentifier = candidate.EffectiveTenantIdentifier;
        string? effectiveCrossTenantId = candidate.EffectiveCrossTenantId;
        string? effectiveCrossTenantIdentifier = candidate.EffectiveCrossTenantIdentifier;
        List<string> mechanisms = [.. candidate.Mechanisms];
        List<IDisposable> disposables = [];
        Action? cleanupAction = null;

        // Pattern B Step 2: Check generic extension method ApplyTenant(IServiceProvider, TTenantInfo) across ALL loaded non-System assemblies
        if (resolvedTenantInfo is not null)
        {
            if (TryInvokeApplyTenantExtension(scopeServices, resolvedTenantInfo, descriptors, out Action? clearAction))
            {
                mechanisms.Add("ApplyTenant");
                if (clearAction is not null)
                {
                    cleanupAction = clearAction;
                }
            }
        }

        // Pattern B Step 3: Populate *MultiTenantContextSetter* / *MultiTenantContextAccessor* / *TenantContextAccessor*
        HashSet<object> touchedInstances = new(ReferenceEqualityComparer.Instance);
        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition || IsSystemOrMicrosoftType(desc.ServiceType))
            {
                continue;
            }

            string serviceName = desc.ServiceType.Name;
            bool isMultiTenantSetter =
                serviceName.Contains("MultiTenantContextSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("MultiTenantContextAccessor", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantContextSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantContextAccessor", StringComparison.OrdinalIgnoreCase);

            bool isWorkContextAccessor =
                serviceName.Contains("WorkContextAccessor", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("WorkContextSetter", StringComparison.OrdinalIgnoreCase);

            bool isStandardTenantSetter =
                serviceName.Contains("TenantContext", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantSetter", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("CurrentTenant", StringComparison.OrdinalIgnoreCase)
                || serviceName.Contains("TenantAccessor", StringComparison.OrdinalIgnoreCase);

            if (!isMultiTenantSetter && !isWorkContextAccessor && !isStandardTenantSetter)
            {
                continue;
            }

            try
            {
                object? service = scopeServices.GetService(desc.ServiceType);
                if (service is null || !touchedInstances.Add(service))
                {
                    continue;
                }

                if (isMultiTenantSetter)
                {
                    if (TryPopulateMultiTenantSetter(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier, disposables))
                    {
                        mechanisms.Add(desc.ServiceType.Name);
                    }
                }
                else if (isWorkContextAccessor)
                {
                    if (TryPopulateWorkContextAccessor(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier))
                    {
                        mechanisms.Add(desc.ServiceType.Name);
                    }
                }
                else if (isStandardTenantSetter)
                {
                    if (TryPopulateStandardTenantContext(service, resolvedTenantInfo, effectiveTenantId, effectiveTenantIdentifier, disposables))
                    {
                        mechanisms.Add(desc.ServiceType.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not bootstrap tenant on service '{ServiceType}': {Message}",
                    desc.ServiceType.FullName,
                    ex.Message);
            }
        }

        return new BootstrappedTenantScope(
            IsBootstrapped: mechanisms.Count > 0,
            TenantId: effectiveTenantId,
            TenantIdentifier: effectiveTenantIdentifier,
            CrossTenantId: effectiveCrossTenantId,
            CrossTenantIdentifier: effectiveCrossTenantIdentifier,
            Mechanism: mechanisms.Count > 0 ? string.Join("+", mechanisms.Distinct(StringComparer.Ordinal)) : null,
            Disposables: disposables,
            CleanupAction: cleanupAction);
    }

    private static List<ServiceDescriptor> GetServiceDescriptors(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            && rawDescriptors is IEnumerable<ServiceDescriptor> descriptors)
        {
            return descriptors.ToList();
        }

        return [];
    }

    private static List<DiscoveredEventConsumer> DiscoverConsumers(IEnumerable<ServiceDescriptor> descriptors)
    {
        List<DiscoveredEventConsumer> discovered = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition)
            {
                continue;
            }

            Type? implType = desc.ImplementationType ?? desc.ImplementationInstance?.GetType();
            if (implType is null || implType.IsAbstract || implType.IsInterface || implType.IsGenericTypeDefinition)
            {
                continue;
            }

            if (IsExcludedFrameworkType(implType))
            {
                continue;
            }

            // Pattern 1: Registered via known generic consumer interface (INotificationHandler<T>, IConsumer<T>, etc.)
            if (desc.ServiceType.IsGenericType
                && ConsumerInterfaceNames.Contains(desc.ServiceType.GetGenericTypeDefinition().Name, StringComparer.Ordinal))
            {
                Type eventType = desc.ServiceType.GetGenericArguments()[0];
                MethodInfo? method = FindConsumerInvokeMethod(implType, desc.ServiceType, eventType, out bool isConsumeContext);
                if (method is not null)
                {
                    string key = $"{implType.FullName}|{eventType.FullName}";
                    if (seenKeys.Add(key))
                    {
                        bool isInProcess = IsInProcessNotificationInterface(desc.ServiceType, implType, method);
                        discovered.Add(new DiscoveredEventConsumer(
                            ServiceType: desc.ServiceType,
                            ImplementationType: implType,
                            EventType: eventType,
                            InvokeMethod: method,
                            UsesMassTransitConsumeContext: isConsumeContext,
                            IsInProcessNotificationHandler: isInProcess));
                    }
                }

                continue;
            }

            // Pattern 2: Concrete/self-registered consumer class implementing a known generic consumer interface
            foreach (Type iface in implType.GetInterfaces())
            {
                if (!iface.IsGenericType
                    || !ConsumerInterfaceNames.Contains(iface.GetGenericTypeDefinition().Name, StringComparer.Ordinal))
                {
                    continue;
                }

                Type eventType = iface.GetGenericArguments()[0];
                MethodInfo? method = FindConsumerInvokeMethod(implType, iface, eventType, out bool isConsumeContext);
                if (method is not null)
                {
                    string key = $"{implType.FullName}|{eventType.FullName}|{method.Name}";
                    if (seenKeys.Add(key))
                    {
                        bool isInProcess = IsInProcessNotificationInterface(iface, implType, method);
                        discovered.Add(new DiscoveredEventConsumer(
                            ServiceType: desc.ServiceType,
                            ImplementationType: implType,
                            EventType: eventType,
                            InvokeMethod: method,
                            UsesMassTransitConsumeContext: isConsumeContext,
                            IsInProcessNotificationHandler: isInProcess));
                    }
                }
            }

            // Pattern 3: Attribute-decorated event/topic subscriber methods (DotNetCore.CAP [CapSubscribe],
            // Dapr [Topic], Kafka/EventBus [EventSubscribe], etc.) on DI-registered services.
            foreach (MethodInfo method in implType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || method.IsGenericMethod)
                {
                    continue;
                }

                bool hasSubscribeAttribute = method
                    .GetCustomAttributes(inherit: true)
                    .Any(static attr =>
                    {
                        string attrName = attr.GetType().Name;
                        return attrName.Contains("Subscribe", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(attrName, "TopicAttribute", StringComparison.OrdinalIgnoreCase);
                    });

                if (!hasSubscribeAttribute)
                {
                    continue;
                }

                ParameterInfo[] ps = method.GetParameters();
                if (ps.Length is < 1 or > 2)
                {
                    continue;
                }

                if (ps.Length == 2 && ps[1].ParameterType != typeof(CancellationToken))
                {
                    continue;
                }

                Type eventType = ps[0].ParameterType;
                if (eventType.IsPrimitive || eventType == typeof(string) || eventType == typeof(CancellationToken))
                {
                    continue;
                }

                string key = $"{implType.FullName}|{eventType.FullName}|{method.Name}";
                if (seenKeys.Add(key))
                {
                    discovered.Add(new DiscoveredEventConsumer(
                        ServiceType: desc.ServiceType,
                        ImplementationType: implType,
                        EventType: eventType,
                        InvokeMethod: method,
                        UsesMassTransitConsumeContext: false,
                        IsInProcessNotificationHandler: false));
                }
            }
        }

        return discovered;
    }

    private static bool IsInProcessNotificationInterface(Type genericConsumerInterface, Type implType, MethodInfo invokeMethod)
    {
        string genericName = genericConsumerInterface.GetGenericTypeDefinition().Name;
        bool isNotificationOrDomainEvent = string.Equals(genericName, "INotificationHandler`1", StringComparison.Ordinal)
            || string.Equals(genericName, "INotificationAsyncHandler`1", StringComparison.Ordinal)
            || string.Equals(genericName, "IDomainEventHandler`1", StringComparison.Ordinal)
            || string.Equals(genericName, "IEventHandler`1", StringComparison.Ordinal);
        if (!isNotificationOrDomainEvent)
        {
            return false;
        }

        // If the handler class or method carries an explicit broker/topic subscribe attribute, it is wire-reachable.
        bool hasSubscribeAttr = implType.GetCustomAttributes(inherit: true)
            .Concat(invokeMethod.GetCustomAttributes(inherit: true))
            .Any(static attr =>
            {
                string attrName = attr.GetType().Name;
                return attrName.Contains("Subscribe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(attrName, "TopicAttribute", StringComparison.OrdinalIgnoreCase);
            });
        return !hasSubscribeAttr;
    }

    private static MethodInfo? FindConsumerInvokeMethod(
        Type implType,
        Type consumerInterface,
        Type eventType,
        out bool usesConsumeContext)
    {
        usesConsumeContext = false;

        if (string.Equals(consumerInterface.GetGenericTypeDefinition().Name, "IConsumer`1", StringComparison.Ordinal))
        {
            MethodInfo? consumeMethod = implType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, "Consume", StringComparison.Ordinal)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType.IsInterface
                    && m.GetParameters()[0].ParameterType.Name.StartsWith("ConsumeContext", StringComparison.Ordinal));

            if (consumeMethod is not null)
            {
                usesConsumeContext = true;
                return consumeMethod;
            }
        }

        foreach (string methodName in ConsumerMethodNames)
        {
            MethodInfo? candidate = implType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (!string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1)
                    {
                        return ps[0].ParameterType.IsAssignableFrom(eventType);
                    }

                    if (ps.Length == 2)
                    {
                        return ps[0].ParameterType.IsAssignableFrom(eventType)
                            && ps[1].ParameterType == typeof(CancellationToken);
                    }

                    return false;
                });

            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task<ConsumerRunResult> InvokeConsumerSafelyAsync(
        ISecurityTestHostContext hostContext,
        DiscoveredEventConsumer consumer,
        Func<BootstrappedTenantScope, object?> payloadFactory,
        Guid fixedMessageId,
        ScopedEfSqlAuditListener sqlListener,
        IConfiguration? config,
        IReadOnlyList<ServiceDescriptor> serviceDescriptors,
        bool bootstrapTenant,
        string? preferredTenantIdentifier,
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        List<ObservedSqlCommand> capturedSql = [];
        Exception? unhandled = null;
        bool timedOut = false;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        await using AsyncServiceScope scope = hostContext.Services.CreateAsyncScope();
        ResolvedTenantCandidate? resolvedCandidate = bootstrapTenant
            ? await ResolveTenantCandidateInScopeAsync(
                    scope.ServiceProvider,
                    config,
                    preferredTenantIdentifier,
                    timeoutCts.Token,
                    serviceDescriptors.ToList())
                .ConfigureAwait(false)
            : null;

        string consumerGroup = ResolveConsumerGroupName(config);
        List<ResolvedConsumerContextInitializer> resolvedInitializers = bootstrapTenant
            ? await ResolveConsumerContextInitializersAsync(
                    scope.ServiceProvider,
                    serviceDescriptors,
                    fixedMessageId,
                    resolvedCandidate?.EffectiveTenantId ?? preferredTenantIdentifier,
                    resolvedCandidate?.EffectiveTenantIdentifier ?? preferredTenantIdentifier,
                    consumerGroup,
                    timeoutCts.Token)
                .ConfigureAwait(false)
            : [];

        // Apply tenant synchronously in InvokeConsumerSafelyAsync's own ExecutionContext so AsyncLocal<T>-backed
        // multi-tenant context accessors flow into consumer DI resolution and handler invocation.
        using BootstrappedTenantScope bootstrapped = resolvedCandidate is not null
            ? ApplyResolvedTenantSynchronouslyInScope(scope.ServiceProvider, resolvedCandidate, serviceDescriptors)
            : BootstrappedTenantScope.Empty;

        List<IDisposable> inboundMessageDisposables = [];
        string? inboundMessageMechanism = null;
        Dictionary<string, string>? capturedHeaders = null;

        try
        {
            if (bootstrapTenant)
            {
                capturedHeaders = BuildCapturedProbeHeaders(
                    fixedMessageId,
                    bootstrapped.TenantId ?? preferredTenantIdentifier,
                    bootstrapped.TenantIdentifier ?? bootstrapped.TenantId ?? preferredTenantIdentifier,
                    consumerGroup,
                    resolvedInitializers);

                List<string> bootstrapMechanisms = [];

                if (resolvedInitializers.Count > 0
                    && ApplyResolvedConsumerContextInitializersSynchronously(
                        scope.ServiceProvider,
                        resolvedInitializers,
                        inboundMessageDisposables,
                        out string? initializerMechanism)
                    && !string.IsNullOrWhiteSpace(initializerMechanism))
                {
                    bootstrapMechanisms.Add(initializerMechanism);
                }

                if (TryBootstrapInboundMessageContextInScope(
                        scope.ServiceProvider,
                        serviceDescriptors,
                        fixedMessageId,
                        bootstrapped.TenantId,
                        bootstrapped.TenantIdentifier,
                        consumerGroup,
                        inboundMessageDisposables,
                        out string? accessorMechanism)
                    && !string.IsNullOrWhiteSpace(accessorMechanism))
                {
                    bootstrapMechanisms.Add(accessorMechanism);
                }

                if (bootstrapMechanisms.Count > 0)
                {
                    inboundMessageMechanism = string.Join("+", bootstrapMechanisms.Distinct(StringComparer.Ordinal));
                }
            }
            if (!TryResolveConsumerInstance(scope.ServiceProvider, consumer, out object? instance, out Exception? resolutionException)
                || instance is null)
            {
                return new ConsumerRunResult(
                    SqlCommands: [],
                    UnhandledException: null,
                    DiResolutionException: resolutionException ?? new InvalidOperationException($"Consumer '{consumer.ImplementationType.FullName}' resolved to null."),
                    TriggeredDownstreamHttpInSandbox: false,
                    TimedOut: false,
                    ReachedHandler: false,
                    PayloadSynthesized: false,
                    BootstrappedTenant: bootstrapped,
                    InboundMessageMechanism: inboundMessageMechanism);
            }

            object? eventPayload = payloadFactory(bootstrapped);
            if (eventPayload is null)
            {
                return new ConsumerRunResult(
                    SqlCommands: [],
                    UnhandledException: null,
                    DiResolutionException: null,
                    TriggeredDownstreamHttpInSandbox: false,
                    TimedOut: false,
                    ReachedHandler: false,
                    PayloadSynthesized: false,
                    BootstrappedTenant: bootstrapped,
                    InboundMessageMechanism: inboundMessageMechanism);
            }

            using (sqlListener.BeginCapture(out capturedSql))
            {
                try
                {
                    object?[] args = BuildInvokeArguments(consumer, eventPayload, fixedMessageId, timeoutCts.Token);
                    object? returnVal = consumer.InvokeMethod.Invoke(instance, args);

                    if (returnVal is Task task)
                    {
                        await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    else if (returnVal is ValueTask valueTask)
                    {
                        await valueTask.AsTask().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                }
                catch (TargetInvocationException tie) when (tie.InnerException is not null)
                {
                    if (tie.InnerException is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    {
                        timedOut = true;
                    }
                    else
                    {
                        unhandled = tie.InnerException;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    timedOut = true;
                }
                catch (Exception ex)
                {
                    unhandled = ex;
                }
            }

            int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
            return new ConsumerRunResult(
                SqlCommands: capturedSql,
                UnhandledException: unhandled,
                DiResolutionException: null,
                TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore,
                TimedOut: timedOut,
                ReachedHandler: true,
                PayloadSynthesized: true,
                BootstrappedTenant: bootstrapped,
                InboundMessageMechanism: inboundMessageMechanism,
                SynthesizedPayload: eventPayload,
                CapturedHeaders: capturedHeaders);
        }
        finally
        {
            for (int i = inboundMessageDisposables.Count - 1; i >= 0; i--)
            {
                try
                {
                    inboundMessageDisposables[i].Dispose();
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Disposing inbound message context handle failed: {Message}",
                        ex.Message);
                }
            }
        }
    }

    private bool TryResolveConsumerInstance(
        IServiceProvider scopedServices,
        DiscoveredEventConsumer consumer,
        out object? instance,
        out Exception? resolutionException)
    {
        instance = null;
        resolutionException = null;

        try
        {
            IEnumerable<object?> resolvedAll = scopedServices.GetServices(consumer.ServiceType);
            object? exact = resolvedAll.FirstOrDefault(s => s is not null && s.GetType() == consumer.ImplementationType);
            if (exact is not null)
            {
                instance = exact;
                return true;
            }

            object? direct = scopedServices.GetService(consumer.ImplementationType);
            if (direct is not null)
            {
                instance = direct;
                return true;
            }

            instance = ActivatorUtilities.CreateInstance(scopedServices, consumer.ImplementationType);
            return instance is not null;
        }
        catch (Exception ex)
        {
            resolutionException = ex;
            _logger.LogWarning(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not resolve consumer '{Type}' in scope: {RootException}",
                consumer.ImplementationType.FullName,
                FormatRootException(ex));
            return false;
        }
    }

    private static object?[] BuildInvokeArguments(
        DiscoveredEventConsumer consumer,
        object eventPayload,
        Guid fixedMessageId,
        CancellationToken ct)
    {
        ParameterInfo[] parameters = consumer.InvokeMethod.GetParameters();
        if (consumer.UsesMassTransitConsumeContext && parameters.Length == 1)
        {
            object consumeContext = FakeConsumeContextProxy.Create(
                parameters[0].ParameterType,
                eventPayload,
                fixedMessageId,
                ct);
            return [consumeContext];
        }

        if (parameters.Length == 1)
        {
            return [eventPayload];
        }

        if (parameters.Length == 2 && parameters[1].ParameterType == typeof(CancellationToken))
        {
            return [eventPayload, ct];
        }

        return [eventPayload];
    }

    private static object? SynthesizeEventInstance(
        Type eventType,
        PayloadKind kind,
        string tenantId,
        string tenantIdentifier,
        Guid fixedId,
        int depth = 0,
        IReadOnlyDictionary<string, string>? seededEntityIds = null,
        string? userAId = null)
    {
        if (eventType.IsAbstract || eventType.IsInterface || depth > 2)
        {
            return null;
        }

        try
        {
            object? instance = null;
            ConstructorInfo? parameterless = eventType.GetConstructor(Type.EmptyTypes);
            if (parameterless is not null)
            {
                instance = parameterless.Invoke(null);
            }
            else
            {
                ConstructorInfo? shortestCtor = eventType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(static c => c.GetParameters().Length)
                    .FirstOrDefault();

                if (shortestCtor is null)
                {
                    return null;
                }

                ParameterInfo[] ctorParams = shortestCtor.GetParameters();
                object?[] ctorArgs = new object?[ctorParams.Length];
                for (int i = 0; i < ctorParams.Length; i++)
                {
                    ctorArgs[i] = SynthesizeValue(
                        ctorParams[i].Name ?? string.Empty,
                        ctorParams[i].ParameterType,
                        kind,
                        tenantId,
                        tenantIdentifier,
                        fixedId,
                        depth,
                        seededEntityIds,
                        userAId);
                }

                instance = shortestCtor.Invoke(ctorArgs);
            }

            if (instance is null)
            {
                return null;
            }

            foreach (PropertyInfo prop in eventType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                try
                {
                    object? val = SynthesizeValue(prop.Name, prop.PropertyType, kind, tenantId, tenantIdentifier, fixedId, depth, seededEntityIds, userAId);
                    if (val is not null)
                    {
                        prop.SetValue(instance, val);
                    }
                    else if (kind == PayloadKind.PoisonPill
                        && (!prop.PropertyType.IsValueType || Nullable.GetUnderlyingType(prop.PropertyType) is not null))
                    {
                        prop.SetValue(instance, null);
                    }
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Skipped property '{Prop}' on '{Type}': {Message}",
                        prop.Name,
                        eventType.Name,
                        ex.Message);
                }
            }

            return instance;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not synthesize event '{Type}': {Message}",
                eventType.FullName,
                ex.Message);
            return null;
        }
    }

    private static object? SynthesizeValue(
        string name,
        Type targetType,
        PayloadKind kind,
        string tenantId,
        string tenantIdentifier,
        Guid fixedId,
        int depth = 0,
        IReadOnlyDictionary<string, string>? seededEntityIds = null,
        string? userAId = null)
    {
        Type effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (effectiveType == typeof(string))
        {
            if (kind == PayloadKind.PoisonPill)
            {
                if (!string.IsNullOrWhiteSpace(tenantId) || !string.IsNullOrWhiteSpace(tenantIdentifier))
                {
                    if (name.Contains("TerminalCode", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("SiteCode", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("PortCode", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("TenantCode", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("TenantIdentifier", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("SiteIdentifier", StringComparison.OrdinalIgnoreCase))
                    {
                        return FirstNonEmpty(tenantIdentifier, tenantId, EventTaintCanary);
                    }

                    if (name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
                    {
                        return FirstNonEmpty(tenantId, tenantIdentifier, EventTaintCanary);
                    }
                }

                if (name.Contains("Id", StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }

                return EventTaintCanary;
            }

            if (name.Contains("TerminalCode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SiteCode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PortCode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("TenantCode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("TenantIdentifier", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SiteIdentifier", StringComparison.OrdinalIgnoreCase))
            {
                return FirstNonEmpty(tenantIdentifier, tenantId, "tenant-a");
            }

            if (name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
            {
                return FirstNonEmpty(tenantId, tenantIdentifier, "tenant-a");
            }

            if (name.Contains("Email", StringComparison.OrdinalIgnoreCase))
            {
                return "probe@example.com";
            }

            if (name.Contains("EventId", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MessageId", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CorrelationId", StringComparison.OrdinalIgnoreCase))
            {
                return fixedId.ToString("D");
            }

            if (TryResolveSeededEntityGuid(name, seededEntityIds, out Guid seededStringGuid))
            {
                return seededStringGuid.ToString("D");
            }

            if (name.Contains("Code", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Number", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("No", StringComparison.OrdinalIgnoreCase))
            {
                return "PROBE01";
            }

            return "probe-event-value";
        }

        if (effectiveType == typeof(Guid))
        {
            if (name.Contains("Tenant", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(tenantId, out Guid parsedTenantGuid))
            {
                return parsedTenantGuid;
            }

            if (kind == PayloadKind.ValidSample)
            {
                if (IsActorOrRecipientProperty(name)
                    && !string.IsNullOrWhiteSpace(userAId)
                    && Guid.TryParse(userAId, out Guid userAGuid)
                    && userAGuid != Guid.Empty)
                {
                    return userAGuid;
                }

                if (TryResolveSeededEntityGuid(name, seededEntityIds, out Guid seededGuid))
                {
                    return seededGuid;
                }
            }

            return kind == PayloadKind.PoisonPill ? Guid.Empty : fixedId;
        }

        if (effectiveType == typeof(int))
        {
            return kind == PayloadKind.PoisonPill ? -2 : 1;
        }

        if (effectiveType == typeof(long))
        {
            return kind == PayloadKind.PoisonPill ? -2L : 1L;
        }

        if (effectiveType == typeof(decimal))
        {
            return kind == PayloadKind.PoisonPill ? -1m : 10.0m;
        }

        if (effectiveType == typeof(double))
        {
            return kind == PayloadKind.PoisonPill ? -1.0 : 10.0;
        }

        if (effectiveType == typeof(bool))
        {
            return true;
        }

        if (effectiveType == typeof(DateTime))
        {
            DateTime anchorUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(12), DateTimeKind.Utc);
            return SynthesizeOrderedUtcTimestamp(name, anchorUtc);
        }

        if (effectiveType == typeof(DateTimeOffset))
        {
            DateTime anchorUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddHours(12), DateTimeKind.Utc);
            return new DateTimeOffset(SynthesizeOrderedUtcTimestamp(name, anchorUtc), TimeSpan.Zero);
        }

        if (effectiveType.IsEnum)
        {
            Array values = Enum.GetValues(effectiveType);
            return values.Length > 0 ? values.GetValue(0) : Activator.CreateInstance(effectiveType);
        }

        // Recursively populate nested complex DTO/record properties (depth <= 2) on ValidSample payloads
        // so handlers traversing nested snapshots/headers execute real business logic instead of hitting NREs.
        if (kind == PayloadKind.ValidSample
            && depth < 2
            && effectiveType.IsClass
            && effectiveType != typeof(object)
            && !effectiveType.IsAbstract
            && !effectiveType.IsArray
            && !typeof(System.Collections.IEnumerable).IsAssignableFrom(effectiveType)
            && !(effectiveType.Namespace?.StartsWith("System", StringComparison.Ordinal) ?? false))
        {
            return SynthesizeEventInstance(effectiveType, kind, tenantId, tenantIdentifier, fixedId, depth + 1, seededEntityIds, userAId);
        }

        return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
    }

    private static bool IsActorOrRecipientProperty(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Contains("UserId", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Recipient", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ApprovedBy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RequestedBy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("CreatedBy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ActorId", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SubmittedBy", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyDictionary<string, string>?> ResolveSeededEntityIdsAsync(
        SecurityScenarioContext context,
        IConfiguration? config,
        IReadOnlyList<ServiceDescriptor> serviceDescriptors,
        WriteSinkRunTracker writeSinkTracker,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> merged = new(StringComparer.OrdinalIgnoreCase);

        if (context.SeededEntityIds is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kv in context.SeededEntityIds)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    merged[kv.Key] = kv.Value;
                }
            }
        }

        MergePropertySeededIds(context.HostContext.Properties, EnterpriseSeededEntityIdsPropertyKey, merged);
        bool hostAlreadyHasSeededIds = HasPopulatedSeededIds(context.HostContext.Properties, SeededEntityIdsPropertyKey);
        MergePropertySeededIds(context.HostContext.Properties, SeededEntityIdsPropertyKey, merged);

        if (!hostAlreadyHasSeededIds)
        {
            Dictionary<string, string> harvested = await AutoHarvestSeededEntityIdsFromDbAsync(
                    context,
                    config,
                    serviceDescriptors,
                    writeSinkTracker,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (KeyValuePair<string, string> kv in harvested)
            {
                merged.TryAdd(kv.Key, kv.Value);
            }

            if (merged.Count > 0)
            {
                context.HostContext.Properties[SeededEntityIdsPropertyKey] =
                    new Dictionary<string, string>(merged, StringComparer.OrdinalIgnoreCase);
            }
        }

        return merged.Count > 0 ? merged : null;
    }

    private static bool HasPopulatedSeededIds(IDictionary<string, object?> properties, string propertyKey)
    {
        if (!properties.TryGetValue(propertyKey, out object? raw)
            || raw is not IEnumerable<KeyValuePair<string, string>> entries)
        {
            return false;
        }

        return entries.Any(static kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value));
    }

    private async Task<Dictionary<string, string>> AutoHarvestSeededEntityIdsFromDbAsync(
        SecurityScenarioContext context,
        IConfiguration? config,
        IReadOnlyList<ServiceDescriptor> serviceDescriptors,
        WriteSinkRunTracker writeSinkTracker,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> harvested = new(StringComparer.OrdinalIgnoreCase);
        if (DbContextSetGenericMethod is null)
        {
            return harvested;
        }

        IReadOnlyList<Type> dbContextTypes = DiscoverDbContextTypes(context.HostContext.Services, serviceDescriptors);
        if (dbContextTypes.Count == 0)
        {
            return harvested;
        }

        using CancellationTokenSource harvestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        harvestCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await using AsyncServiceScope scope = context.HostContext.Services.CreateAsyncScope();
            ResolvedTenantCandidate candidate = await ResolveTenantCandidateInScopeAsync(
                    scope.ServiceProvider,
                    config,
                    context.TenantAId,
                    harvestCts.Token,
                    serviceDescriptors.ToList())
                .ConfigureAwait(false);

            using BootstrappedTenantScope bootstrapped = ApplyResolvedTenantSynchronouslyInScope(
                scope.ServiceProvider,
                candidate,
                serviceDescriptors);

            HashSet<string> allowedTenants = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(bootstrapped.TenantId))
            {
                allowedTenants.Add(bootstrapped.TenantId);
            }

            if (!string.IsNullOrWhiteSpace(bootstrapped.TenantIdentifier))
            {
                allowedTenants.Add(bootstrapped.TenantIdentifier);
            }

            if (!string.IsNullOrWhiteSpace(context.TenantAId))
            {
                allowedTenants.Add(context.TenantAId);
            }

            string? disallowedTenant = !string.IsNullOrWhiteSpace(context.TenantBId)
                && !allowedTenants.Contains(context.TenantBId)
                ? context.TenantBId
                : null;

            using IDisposable httpScope = SecurityEntityOwnershipResolver.EnsureDefaultHttpContextIfMissing(scope.ServiceProvider);

            foreach (Type dbContextType in dbContextTypes)
            {
                harvestCts.Token.ThrowIfCancellationRequested();

                DbContext? dbContext;
                List<IEntityType> entityTypes;
                try
                {
                    dbContext = scope.ServiceProvider.GetService(dbContextType) as DbContext;
                    if (dbContext is null)
                    {
                        continue;
                    }

                    entityTypes = [.. dbContext.Model.GetEntityTypes()];
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] DbContextUnavailable: {DbContextType}: {Message}",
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
                    if (!string.IsNullOrWhiteSpace(tableName)
                        && writeSinkTracker.IsConfiguredPassiveEntity(clrType.Name, tableName) != WriteSinkPassiveReason.None)
                    {
                        continue;
                    }

                    IKey? primaryKey = entityType.FindPrimaryKey();
                    if (primaryKey is null || primaryKey.Properties.Count != 1)
                    {
                        continue;
                    }

                    IProperty pkProperty = primaryKey.Properties[0];
                    PropertyInfo? pkClrProperty = pkProperty.PropertyInfo
                        ?? clrType.GetProperty(pkProperty.Name, BindingFlags.Public | BindingFlags.Instance);
                    if (pkClrProperty is null || !pkClrProperty.CanRead)
                    {
                        continue;
                    }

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

                        if (QueryableTakeGenericMethod is not null)
                        {
                            query = QueryableTakeGenericMethod.MakeGenericMethod(clrType).Invoke(null, [query, 50]) ?? query;
                        }

                        if (query is not System.Collections.IEnumerable enumerable)
                        {
                            continue;
                        }

                        string? bestId = null;
                        int bestScore = int.MinValue;

                        foreach (object? row in enumerable)
                        {
                            if (row is null || IsSoftDeletedEntity(row, clrType))
                            {
                                continue;
                            }

                            if (!MatchesTenantAEntity(row, clrType, allowedTenants, disallowedTenant))
                            {
                                continue;
                            }

                            string? idValue = ExtractScalarEntityId(row, pkClrProperty);
                            if (string.IsNullOrWhiteSpace(idValue))
                            {
                                continue;
                            }

                            int score = ScoreSeededEntityActionability(row, clrType);
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestId = idValue;
                                if (bestScore >= 3)
                                {
                                    break;
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(bestId))
                        {
                            harvested.TryAdd(clrType.Name, bestId);
                            if (clrType.Name.Length > 6 && clrType.Name.EndsWith("Entity", StringComparison.OrdinalIgnoreCase))
                            {
                                harvested.TryAdd(clrType.Name[..^6], bestId);
                            }

                            if (!string.IsNullOrWhiteSpace(tableName))
                            {
                                harvested.TryAdd(tableName, bestId);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            ex,
                            "[EventConsumerSecuritySimulationModule] Skipped auto-harvesting seeded IDs from '{DbContext}.{Entity}': {Message}",
                            dbContextType.Name,
                            clrType.Name,
                            ex.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Auto-harvesting seeded entity IDs failed gracefully: {Message}",
                ex.Message);
        }

        return harvested;
    }

    private static IReadOnlyList<Type> DiscoverDbContextTypes(
        IServiceProvider rootServices,
        IReadOnlyList<ServiceDescriptor> serviceDescriptors)
    {
        HashSet<Type> types = [];

        RegisteredHostServiceCatalog? catalog = rootServices.GetService<RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                types.Add(ctxType);
            }
        }

        foreach (ServiceDescriptor descriptor in serviceDescriptors)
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

        return [.. types];
    }

    private static bool IsSoftDeletedEntity(object entity, Type clrType)
    {
        foreach (string flagName in new[] { "IsDeleted", "Deleted", "IsArchived" })
        {
            PropertyInfo? prop = clrType.GetProperty(flagName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null && prop.CanRead && prop.PropertyType == typeof(bool))
            {
                if (prop.GetValue(entity) is true)
                {
                    return true;
                }
            }
        }

        foreach (string tsName in new[] { "DeletedAt", "DeletedAtUtc", "DeletedTime", "DeletionTime" })
        {
            PropertyInfo? prop = clrType.GetProperty(tsName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null && prop.CanRead && prop.GetValue(entity) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesTenantAEntity(
        object entity,
        Type clrType,
        HashSet<string> allowedTenants,
        string? disallowedTenant)
    {
        if (allowedTenants.Count == 0 && string.IsNullOrWhiteSpace(disallowedTenant))
        {
            return true;
        }

        string? entityTenant = ReadStringProperty(entity, clrType, "TenantId", "SiteCode", "TenantCode", "TerminalCode", "TenantIdentifier");
        if (string.IsNullOrWhiteSpace(entityTenant))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(disallowedTenant)
            && string.Equals(entityTenant, disallowedTenant, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return allowedTenants.Count == 0 || allowedTenants.Contains(entityTenant);
    }

    private static string? ExtractScalarEntityId(object entity, PropertyInfo pkProp)
    {
        object? raw = pkProp.GetValue(entity);
        if (raw is null)
        {
            return null;
        }

        if (raw is Guid guid)
        {
            return guid == Guid.Empty ? null : guid.ToString("D");
        }

        if (raw is string s)
        {
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return Convert.ToString(raw, CultureInfo.InvariantCulture);
    }

    private static int ScoreSeededEntityActionability(object entity, Type clrType)
    {
        int best = 1;
        bool sawStatus = false;

        foreach (PropertyInfo prop in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (!prop.Name.Contains("Status", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? rawStatus = prop.GetValue(entity)?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(rawStatus))
            {
                continue;
            }

            sawStatus = true;
            if (string.Equals(rawStatus, "PENDING", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "DRAFT", StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            if (rawStatus.Contains("PENDING", StringComparison.OrdinalIgnoreCase)
                || rawStatus.Contains("DRAFT", StringComparison.OrdinalIgnoreCase))
            {
                best = Math.Max(best, 2);
            }
            else if (string.Equals(rawStatus, "ACCEPTED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "APPROVED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "CLOSED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "CANCELED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
            {
                if (best <= 1)
                {
                    best = 0;
                }
            }
        }

        return sawStatus ? best : 1;
    }

    internal static (bool HasDurableBoundedRetry, string Summary) InspectEventBusRetryPosture(
        IServiceProvider rootServices,
        IConfiguration? config,
        IReadOnlyList<ServiceDescriptor> descriptors)
    {
        bool hasDurableStore = false;
        int? failedRetryCount = null;
        int? failedRetryInterval = null;
        HashSet<Type> inspectedOptionTypes = [];

        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService)
            {
                continue;
            }

            string serviceName = desc.ServiceType.Name;
            string implName = desc.ImplementationType?.Name ?? desc.ImplementationInstance?.GetType().Name ?? string.Empty;

            if (!IsSystemOrMicrosoftType(desc.ServiceType)
                && (MatchesDurableBusDescriptorName(serviceName) || MatchesDurableBusDescriptorName(implName)))
            {
                hasDurableStore = true;
            }

            foreach (Type candidateOptionsType in ExtractBusOptionsCandidateTypes(desc))
            {
                if (!inspectedOptionTypes.Add(candidateOptionsType))
                {
                    continue;
                }

                hasDurableStore = true;
                (int? retryCount, int? retryInterval) = TryReadRetrySettingsFromOptions(rootServices, candidateOptionsType);
                if (retryCount is > 0 && failedRetryCount is null)
                {
                    failedRetryCount = retryCount;
                }

                if (retryInterval is > 0 && failedRetryInterval is null)
                {
                    failedRetryInterval = retryInterval;
                }
            }
        }

        if (config is not null)
        {
            if (failedRetryCount is null)
            {
                failedRetryCount = TryReadPositiveIntConfig(
                    config,
                    "EventBus:FailedRetryCount",
                    "Cap:FailedRetryCount",
                    ":FailedRetryCount");
            }

            if (failedRetryInterval is null)
            {
                failedRetryInterval = TryReadPositiveIntConfig(
                    config,
                    "EventBus:FailedRetryInterval",
                    "Cap:FailedRetryInterval",
                    ":FailedRetryInterval");
            }
        }

        if (failedRetryCount is > 0)
        {
            string summary = failedRetryInterval is > 0
                ? $"DurableStoreBoundedRetry(FailedRetryCount={failedRetryCount.Value.ToString(CultureInfo.InvariantCulture)}, IntervalSec={failedRetryInterval.Value.ToString(CultureInfo.InvariantCulture)})"
                : $"DurableStoreBoundedRetry(FailedRetryCount={failedRetryCount.Value.ToString(CultureInfo.InvariantCulture)})";
            return (true, summary);
        }

        if (hasDurableStore)
        {
            return (true, "DurableInboxDetected");
        }

        return (false, "UnknownRetryPolicy");
    }

    private static bool MatchesDurableBusDescriptorName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return string.Equals(typeName, "IInbox", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Inbox", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Outbox", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DataStorage", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("ReceivedMessage", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("CapOptions", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("EventBusOptions", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<Type> ExtractBusOptionsCandidateTypes(ServiceDescriptor desc)
    {
        Type serviceType = desc.ServiceType;
        if (serviceType.IsGenericType && !serviceType.IsGenericTypeDefinition)
        {
            string genDefName = serviceType.GetGenericTypeDefinition().Name;
            if (genDefName is "IOptions`1" or "IConfigureOptions`1" or "IPostConfigureOptions`1"
                or "IOptionsMonitor`1" or "IOptionsSnapshot`1" or "IValidateOptions`1")
            {
                Type arg = serviceType.GetGenericArguments()[0];
                if (IsBusOptionsType(arg))
                {
                    yield return arg;
                }
            }
        }

        if (IsBusOptionsType(serviceType))
        {
            yield return serviceType;
        }

        if (desc.ImplementationType is not null && IsBusOptionsType(desc.ImplementationType))
        {
            yield return desc.ImplementationType;
        }
    }

    private static bool IsBusOptionsType(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition || IsSystemOrMicrosoftType(type))
        {
            return false;
        }

        return type.Name.Contains("EventBusOptions", StringComparison.OrdinalIgnoreCase)
            || type.Name.Contains("CapOptions", StringComparison.OrdinalIgnoreCase);
    }

    private static (int? RetryCount, int? RetryInterval) TryReadRetrySettingsFromOptions(
        IServiceProvider rootServices,
        Type optionsType)
    {
        try
        {
            object? optionsInstance = null;
            Type iOptionsType = typeof(IOptions<>).MakeGenericType(optionsType);
            object? wrapper = rootServices.GetService(iOptionsType);
            if (wrapper is not null)
            {
                PropertyInfo? valueProp = iOptionsType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                optionsInstance = valueProp?.GetValue(wrapper);
            }

            optionsInstance ??= rootServices.GetService(optionsType);
            if (optionsInstance is null)
            {
                return (null, null);
            }

            int? retryCount = ReadPositiveIntProperty(optionsInstance, optionsType, "FailedRetryCount");
            int? retryInterval = ReadPositiveIntProperty(optionsInstance, optionsType, "FailedRetryInterval");
            return (retryCount, retryInterval);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Failed reading retry posture from options '{OptionsType}': {Message}",
                optionsType.FullName,
                ex.Message);
            return (null, null);
        }
    }

    private static int? ReadPositiveIntProperty(object instance, Type type, string propertyName)
    {
        PropertyInfo? prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length > 0)
        {
            return null;
        }

        object? raw = prop.GetValue(instance);
        if (raw is int intVal && intVal > 0)
        {
            return intVal;
        }

        if (raw is long longVal && longVal is > 0 and <= int.MaxValue)
        {
            return (int)longVal;
        }

        if (raw is TimeSpan ts && ts.TotalSeconds >= 1 && ts.TotalSeconds <= int.MaxValue)
        {
            return (int)Math.Round(ts.TotalSeconds);
        }

        return null;
    }

    private static int? TryReadPositiveIntConfig(
        IConfiguration config,
        string primaryKey,
        string secondaryKey,
        string suffix)
    {
        foreach (string key in new[] { primaryKey, secondaryKey })
        {
            string? raw = config[key];
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        try
        {
            foreach (KeyValuePair<string, string?> entry in config.AsEnumerable())
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
                {
                    continue;
                }

                if (entry.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                    && parsed > 0)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Failed scanning IConfiguration for '{Suffix}': {Message}",
                suffix,
                ex.Message);
        }

        return null;
    }

    internal static string ExtractTopApplicationStackFrame(Exception ex)
    {
        List<Exception> chain = [];
        Exception? current = ex;
        int depth = 0;
        while (current is not null && depth++ < 16)
        {
            chain.Add(current);
            current = current.InnerException;
        }

        // Prefer innermost exception stack trace first so wrapped exceptions point to the real crashing line.
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            string? trace = chain[i].StackTrace;
            if (string.IsNullOrWhiteSpace(trace))
            {
                continue;
            }

            string[] lines = trace.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("at ", StringComparison.Ordinal))
                {
                    trimmed = trimmed[3..].Trim();
                }

                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("---", StringComparison.Ordinal))
                {
                    continue;
                }

                string methodPart = trimmed;
                string? fileLineFormatted = null;

                int inIdx = trimmed.LastIndexOf(" in ", StringComparison.Ordinal);
                if (inIdx > 0)
                {
                    string locationCandidate = trimmed[(inIdx + 4)..].Trim();
                    Match fileMatch = StackFrameFileLineRegex.Match(locationCandidate);
                    if (fileMatch.Success)
                    {
                        methodPart = trimmed[..inIdx].Trim();
                        string filePath = fileMatch.Groups["file"].Value.Trim();
                        string fileName = Path.GetFileName(filePath);
                        string lineNum = fileMatch.Groups["line"].Value;
                        if (!string.IsNullOrWhiteSpace(fileName))
                        {
                            fileLineFormatted = $"({fileName}:{lineNum})";
                        }
                    }
                }

                // Strip parameter list (...) to produce a clean Type.Method symbol.
                int parenIdx = methodPart.IndexOf('(');
                if (parenIdx > 0)
                {
                    methodPart = methodPart[..parenIdx].Trim();
                }

                // Normalize compiler-generated async state machine frames: Namespace.Type.<HandleAsync>d__4.MoveNext -> Namespace.Type.HandleAsync
                methodPart = AsyncStateMachineFrameRegex.Replace(methodPart, ".$1");

                if (string.IsNullOrWhiteSpace(methodPart) || IsFrameworkStackFrame(methodPart))
                {
                    continue;
                }

                return fileLineFormatted is not null
                    ? $"{methodPart}{fileLineFormatted}"
                    : methodPart;
            }
        }

        MethodBase? targetSite = chain[^1].TargetSite ?? ex.TargetSite;
        if (targetSite?.DeclaringType is not null)
        {
            string symbol = $"{targetSite.DeclaringType.FullName}.{targetSite.Name}";
            if (!IsFrameworkStackFrame(symbol))
            {
                return symbol;
            }
        }

        return "UnknownFrame";
    }

    private static bool IsFrameworkStackFrame(string methodSymbol)
    {
        if (methodSymbol.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
        {
            return false;
        }

        return methodSymbol.StartsWith("System.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Microsoft.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Castle.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Autofac.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("Internal.", StringComparison.Ordinal)
            || methodSymbol.StartsWith("InvokeStub_", StringComparison.Ordinal)
            || methodSymbol.StartsWith("lambda_method", StringComparison.Ordinal);
    }

    internal static IReadOnlyList<string> CollectNullNullableReferenceProperties(object? payload)
    {
        List<string> nullProps = [];
        if (payload is null)
        {
            return nullProps;
        }

        Type payloadType = payload.GetType();
        foreach (PropertyInfo prop in payloadType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0 || prop.PropertyType.IsValueType)
            {
                continue;
            }

            try
            {
                if (prop.GetValue(payload) is null)
                {
                    nullProps.Add(prop.Name);
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not inspect property '{Prop}' on '{Type}' for null-field evidence: {Message}",
                    prop.Name,
                    payloadType.Name,
                    ex.Message);
            }
        }

        return nullProps;
    }

    internal static string SerializeSanitizedEventPayload(object? payload)
    {
        if (payload is null)
        {
            return "null";
        }

        try
        {
            string json = JsonSerializer.Serialize(payload, SanitizedPayloadJsonOptions);
            return Truncate(json, 500);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not serialize event payload '{Type}' for evidence: {Message}",
                payload.GetType().FullName,
                ex.Message);
            return "{}";
        }
    }

    internal static IReadOnlyList<string> ExtractWriteTableNames(IReadOnlyList<ObservedSqlCommand> commands)
    {
        List<string> tables = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (ObservedSqlCommand cmd in commands)
        {
            if (!ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                continue;
            }

            bool matchedAny = false;
            if (!string.IsNullOrWhiteSpace(cmd.CommandText))
            {
                foreach (Regex regex in WriteSqlTableRegexes)
                {
                    foreach (Match match in regex.Matches(cmd.CommandText))
                    {
                        string schema = match.Groups[1].Value.Trim();
                        string table = match.Groups[2].Value.Trim();
                        if (string.IsNullOrWhiteSpace(table)
                            || string.Equals(table, "SET", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(table, "WHERE", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(table, "VALUES", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(table, "SELECT", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string qualified = !string.IsNullOrWhiteSpace(schema) ? $"{schema}.{table}" : table;
                        matchedAny = true;
                        if (seen.Add(qualified))
                        {
                            tables.Add(qualified);
                        }
                    }
                }
            }

            if (!matchedAny && !string.IsNullOrWhiteSpace(cmd.TableName) && seen.Add(cmd.TableName))
            {
                tables.Add(cmd.TableName);
            }
        }

        return tables;
    }

    private static (IReadOnlyList<string> AllTables, List<string> BusinessTables, List<string> InfraTables, List<WriteSinkPassiveReason> PassiveReasons) PartitionWriteTables(
        IReadOnlyList<ObservedSqlCommand> commands,
        WriteSinkRunTracker writeSinkTracker,
        string callerKey)
    {
        List<string> allTables = [];
        List<string> businessTables = [];
        List<string> infraTables = [];
        List<WriteSinkPassiveReason> passiveReasons = [];
        HashSet<string> seenAll = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenBusiness = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenInfra = new(StringComparer.OrdinalIgnoreCase);

        foreach (ObservedSqlCommand cmd in commands)
        {
            if (!ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                continue;
            }

            IReadOnlyList<string> qualifiedTables = ExtractWriteTableNames([cmd]);
            if (qualifiedTables.Count == 0 && !string.IsNullOrWhiteSpace(cmd.TableName))
            {
                qualifiedTables = [cmd.TableName];
            }

            if (qualifiedTables.Count == 0)
            {
                continue;
            }

            WriteSinkPassiveReason reason = writeSinkTracker.ClassifyWrite(callerKey, cmd);
            foreach (string table in qualifiedTables)
            {
                if (seenAll.Add(table))
                {
                    allTables.Add(table);
                }

                if (reason == WriteSinkPassiveReason.None)
                {
                    if (seenBusiness.Add(table))
                    {
                        businessTables.Add(table);
                    }
                }
                else
                {
                    passiveReasons.Add(reason);
                    if (seenInfra.Add(table))
                    {
                        infraTables.Add(table);
                    }
                }
            }
        }

        // If a table had both a substantive write (e.g. UPDATE/DELETE) and a passive write, treat it as business.
        if (businessTables.Count > 0 && infraTables.Count > 0)
        {
            infraTables.RemoveAll(t => seenBusiness.Contains(t));
        }

        return (allTables, businessTables, infraTables, passiveReasons);
    }

    private static string? AppendWriteTablesDetail(
        string? existingDetails,
        int sqlWrites,
        IReadOnlyList<ObservedSqlCommand> commands,
        WriteSinkRunTracker writeSinkTracker,
        string callerKey)
    {
        (IReadOnlyList<string> writeTables, List<string> businessTables, List<string> infraTables, List<WriteSinkPassiveReason> passiveReasons) =
            PartitionWriteTables(commands, writeSinkTracker, callerKey);
        if (writeTables.Count == 0)
        {
            return existingDetails;
        }

        bool infraBusWritesOnly = infraTables.Count > 0 && businessTables.Count == 0;
        if (sqlWrites <= 0 && !infraBusWritesOnly)
        {
            return existingDetails;
        }

        List<string> segments = [$"WriteTables=[{string.Join(", ", writeTables)}]"];
        if (infraTables.Count > 0)
        {
            if (businessTables.Count > 0)
            {
                segments.Add($"BusinessWriteTables=[{string.Join(", ", businessTables)}]");
                segments.Add($"InfraWriteTables=[{string.Join(", ", infraTables)}]");
            }
            else
            {
                segments.Add("InfraBusWritesOnly=True");
            }

            if (passiveReasons.Count > 0)
            {
                segments.Add($"PassiveReason={WriteSinkRunTracker.FormatPassiveReasons(passiveReasons)}");
            }
        }

        string combined = string.Join("; ", segments);
        return string.IsNullOrWhiteSpace(existingDetails)
            ? combined
            : $"{existingDetails}; {combined}";
    }

    private static Dictionary<string, string> BuildCapturedProbeHeaders(
        Guid messageId,
        string? tenantId,
        string? tenantIdentifier,
        string consumerGroup,
        IReadOnlyList<ResolvedConsumerContextInitializer> resolvedInitializers)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["message-id"] = messageId.ToString("D")
        };

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            headers["x-tenant-id"] = tenantId;
        }

        if (!string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            headers["x-site-code"] = tenantIdentifier;
        }

        if (!string.IsNullOrWhiteSpace(consumerGroup))
        {
            headers["group"] = consumerGroup;
        }

        foreach (ResolvedConsumerContextInitializer initializer in resolvedInitializers)
        {
            foreach (KeyValuePair<string, string> kv in initializer.NonNullableHeaders)
            {
                if (headers.Count >= 8)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    headers.TryAdd(kv.Key, kv.Value);
                }
            }
        }

        return headers;
    }

    private static string FormatHeadersForEvidence(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return "none";
        }

        List<string> parts = [];
        foreach (KeyValuePair<string, string> kv in headers)
        {
            string cleanKey = kv.Key.Replace(";", string.Empty, StringComparison.Ordinal).Trim();
            string cleanVal = kv.Value.Replace(";", string.Empty, StringComparison.Ordinal).Trim();
            if (!string.IsNullOrWhiteSpace(cleanKey))
            {
                parts.Add($"{cleanKey}={cleanVal}");
            }
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "none";
    }

    private static void MergePropertySeededIds(
        IDictionary<string, object?> properties,
        string propertyKey,
        Dictionary<string, string> target)
    {
        if (!properties.TryGetValue(propertyKey, out object? raw)
            || raw is not IEnumerable<KeyValuePair<string, string>> entries)
        {
            return;
        }

        foreach (KeyValuePair<string, string> kv in entries)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                target[kv.Key] = kv.Value;
            }
        }
    }

    private static bool TryResolveSeededEntityGuid(
        string propertyName,
        IReadOnlyDictionary<string, string>? seededEntityIds,
        out Guid seededGuid)
    {
        seededGuid = Guid.Empty;
        if (seededEntityIds is null
            || seededEntityIds.Count == 0
            || string.IsNullOrWhiteSpace(propertyName)
            || !propertyName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            || propertyName.Length <= 2
            || IsMessageIdentityProperty(propertyName))
        {
            return false;
        }

        string rawStem = propertyName[..^2];
        string normalizedStem = NormalizeEntityStem(rawStem);
        if (string.IsNullOrEmpty(normalizedStem))
        {
            return false;
        }

        string singularStem = SingularizeStem(normalizedStem);

        foreach (KeyValuePair<string, string> kv in seededEntityIds)
        {
            if (!Guid.TryParse(kv.Value, out Guid candidate) || candidate == Guid.Empty)
            {
                continue;
            }

            if (KeyMatchesEntityStem(kv.Key, normalizedStem, singularStem))
            {
                seededGuid = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool IsMessageIdentityProperty(string propertyName)
    {
        return string.Equals(propertyName, "EventId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propertyName, "MessageId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propertyName, "CorrelationId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propertyName, "CausationId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propertyName, "TenantId", StringComparison.OrdinalIgnoreCase);
    }

    private static bool KeyMatchesEntityStem(string key, string normalizedStem, string singularStem)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string[] segments = key.Split(['/', ' ', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            if (segment.StartsWith('{') || segment.Equals("api", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidate = segment;
            if (candidate.EndsWith("Id", StringComparison.OrdinalIgnoreCase) && candidate.Length > 2)
            {
                candidate = candidate[..^2];
            }

            string normalizedKey = NormalizeEntityStem(candidate);
            if (string.IsNullOrEmpty(normalizedKey))
            {
                continue;
            }

            string singularKey = SingularizeStem(normalizedKey);
            if (string.Equals(normalizedKey, normalizedStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(singularKey, singularStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedKey, singularStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(singularKey, normalizedStem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeEntityStem(string value)
    {
        StringBuilder sb = new(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string SingularizeStem(string normalized)
    {
        if (normalized.Length > 3 && normalized.EndsWith("ies", StringComparison.Ordinal))
        {
            return normalized[..^3] + "y";
        }

        if (normalized.Length > 2 && normalized.EndsWith('s') && !normalized.EndsWith("ss", StringComparison.Ordinal))
        {
            return normalized[..^1];
        }

        return normalized;
    }

    private static DateTime SynthesizeOrderedUtcTimestamp(string propertyName, DateTime anchorUtc)
    {
        if (propertyName.Contains("End", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Etd", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Departure", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Expire", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Until", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Finish", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Close", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Complete", StringComparison.OrdinalIgnoreCase)
            || propertyName.StartsWith("To", StringComparison.OrdinalIgnoreCase))
        {
            return anchorUtc.AddHours(24);
        }

        if (propertyName.Contains("Etb", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Berth", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Mid", StringComparison.OrdinalIgnoreCase))
        {
            return anchorUtc.AddHours(6);
        }

        return anchorUtc;
    }

    private static (int Reads, int Writes) CountSqlOperations(
        IReadOnlyList<ObservedSqlCommand> commands,
        WriteSinkRunTracker writeSinkTracker,
        string callerKey)
    {
        int reads = 0;
        int writes = 0;
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                if (writeSinkTracker.ClassifyWrite(callerKey, cmd) == WriteSinkPassiveReason.None)
                {
                    writes++;
                }
            }
            else if (string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmd.Operation, "READ", StringComparison.OrdinalIgnoreCase))
            {
                reads++;
            }
        }

        return (reads, writes);
    }

    private static List<ConfiguredTenantEntry> ExtractConfiguredTenants(IConfiguration? config)
    {
        List<ConfiguredTenantEntry> results = [];
        if (config is null)
        {
            return results;
        }

        try
        {
            Queue<(IConfigurationSection Section, int Depth)> queue = new();
            foreach (IConfigurationSection root in config.GetChildren())
            {
                queue.Enqueue((root, 0));
            }

            while (queue.Count > 0)
            {
                (IConfigurationSection current, int depth) = queue.Dequeue();
                if (depth > 6)
                {
                    continue;
                }

                if (string.Equals(current.Key, "Tenants", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (IConfigurationSection child in current.GetChildren())
                    {
                        string? id = FirstNonEmpty(child["Id"], child["TenantId"]);
                        string? identifier = FirstNonEmpty(child["Identifier"], child["SiteCode"], child["Code"], child["TerminalCode"], child["Name"]);
                        if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(identifier))
                        {
                            results.Add(new ConfiguredTenantEntry(id, identifier));
                        }
                    }

                    continue;
                }

                foreach (IConfigurationSection child in current.GetChildren())
                {
                    queue.Enqueue((child, depth + 1));
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Failed scanning IConfiguration for tenant definitions: {Message}",
                ex.Message);
        }

        return results;
    }

    private static ConfiguredTenantEntry? SelectPreferredConfigTenant(
        IReadOnlyList<ConfiguredTenantEntry> entries,
        string? preferred)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            ConfiguredTenantEntry? match = entries.FirstOrDefault(e =>
                string.Equals(e.Id, preferred, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Identifier, preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return entries[0];
    }

    private static bool AreSameTenant(ConfiguredTenantEntry a, ConfiguredTenantEntry b)
    {
        if (!string.IsNullOrWhiteSpace(a.Id) && !string.IsNullOrWhiteSpace(b.Id)
            && string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(a.Identifier) && !string.IsNullOrWhiteSpace(b.Identifier)
            && string.Equals(a.Identifier, b.Identifier, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static async Task<List<object>> QueryTenantStoreAsync(
        object store,
        Type registeredServiceType,
        string? preferredIdentifier,
        CancellationToken ct)
    {
        List<object> tenants = [];
        Type storeType = store.GetType();
        List<Type> searchTypes = [storeType];
        if (!searchTypes.Contains(registeredServiceType))
        {
            searchTypes.Add(registeredServiceType);
        }

        foreach (Type iface in storeType.GetInterfaces())
        {
            if (!searchTypes.Contains(iface))
            {
                searchTypes.Add(iface);
            }
        }

        // Try GetAllAsync() / GetAllAsync(CancellationToken)
        MethodInfo? getAll = searchTypes
            .SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .FirstOrDefault(static m =>
                string.Equals(m.Name, "GetAllAsync", StringComparison.OrdinalIgnoreCase)
                && (m.GetParameters().Length == 0
                    || (m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(CancellationToken))));

        if (getAll is not null)
        {
            object?[] args = getAll.GetParameters().Length == 1 ? [ct] : [];
            object? raw = await AwaitMaybeAsyncResultAsync(getAll.Invoke(store, args), ct).ConfigureAwait(false);
            if (raw is System.Collections.IEnumerable enumerable and not string)
            {
                foreach (object? item in enumerable)
                {
                    if (item is not null)
                    {
                        tenants.Add(item);
                    }
                }
            }
        }

        if (tenants.Count > 0 || string.IsNullOrWhiteSpace(preferredIdentifier))
        {
            return tenants;
        }

        // Fallback: TryGetByIdentifierAsync(string) or TryGetAsync(string)
        MethodInfo? tryGet = searchTypes
            .SelectMany(static t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .FirstOrDefault(static m =>
                (string.Equals(m.Name, "TryGetByIdentifierAsync", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(m.Name, "TryGetAsync", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(m.Name, "GetByIdentifierAsync", StringComparison.OrdinalIgnoreCase))
                && m.GetParameters().Length >= 1
                && m.GetParameters()[0].ParameterType == typeof(string)
                && (m.GetParameters().Length == 1
                    || (m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(CancellationToken))));

        if (tryGet is not null)
        {
            object?[] args = tryGet.GetParameters().Length == 2
                ? [preferredIdentifier, ct]
                : [preferredIdentifier];
            object? raw = await AwaitMaybeAsyncResultAsync(tryGet.Invoke(store, args), ct).ConfigureAwait(false);
            if (raw is not null)
            {
                tenants.Add(raw);
            }
        }

        return tenants;
    }

    private static async Task<object?> AwaitMaybeAsyncResultAsync(object? result, CancellationToken ct)
    {
        if (result is null)
        {
            return null;
        }

        if (result is Task task)
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
            PropertyInfo? resultProp = task.GetType().GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
            return resultProp?.GetValue(task);
        }

        Type resultType = result.GetType();
        if (resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            MethodInfo? asTask = resultType.GetMethod("AsTask", Type.EmptyTypes);
            if (asTask?.Invoke(result, null) is Task valueAsTask)
            {
                await valueAsTask.WaitAsync(ct).ConfigureAwait(false);
                PropertyInfo? resultProp = valueAsTask.GetType().GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
                return resultProp?.GetValue(valueAsTask);
            }
        }

        return result;
    }

    private static object? SelectPreferredTenantObject(IReadOnlyList<object> tenants, string? preferred)
    {
        if (tenants.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred))
        {
            foreach (object candidate in tenants)
            {
                (string? id, string? identifier) = ExtractTenantIdentity(candidate);
                if (string.Equals(id, preferred, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(identifier, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return tenants[0];
    }

    private static (string? TenantId, string? TenantIdentifier) ExtractTenantIdentity(object tenantInfo)
    {
        Type type = tenantInfo.GetType();
        string? id = ReadStringProperty(tenantInfo, type, "Id", "TenantId");
        string? identifier = ReadStringProperty(tenantInfo, type, "Identifier", "SiteCode", "Code", "TerminalCode", "Name");
        return (id, identifier);
    }

    private static string? ReadStringProperty(object instance, Type type, params string[] names)
    {
        foreach (string name in names)
        {
            PropertyInfo? prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            object? val = prop.GetValue(instance);
            if (val is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s.Trim();
            }

            if (val is Guid g && g != Guid.Empty)
            {
                return g.ToString("D");
            }
        }

        return null;
    }

    private static async Task<object?> TryInvokeResolveTenantAsync(
        IServiceProvider scopeServices,
        string tenantIdentifier,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            return null;
        }

        foreach (CachedTenantExtensionMethods cached in GetCachedTenantExtensions())
        {
            foreach (MethodInfo method in cached.ResolveTenantMethods)
            {
                if (method.IsGenericMethodDefinition)
                {
                    continue;
                }

                ParameterInfo[] ps = method.GetParameters();
                object?[] args = ps.Length == 3
                    ? [scopeServices, tenantIdentifier, ct]
                    : [scopeServices, tenantIdentifier];

                try
                {
                    object? raw = await AwaitMaybeAsyncResultAsync(method.Invoke(null, args), ct)
                        .ConfigureAwait(false);
                    if (raw is not null)
                    {
                        return raw;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] ResolveTenantAsync extension '{Type}.{Method}' threw for '{Identifier}': {Message}",
                        method.DeclaringType?.FullName,
                        method.Name,
                        tenantIdentifier,
                        ex.Message);
                }
            }
        }

        return null;
    }

    private static bool TryInvokeApplyTenantExtension(
        IServiceProvider scopeServices,
        object tenantInfo,
        IReadOnlyList<ServiceDescriptor> descriptors,
        out Action? clearAction)
    {
        _ = descriptors;
        clearAction = null;
        Type tenantInfoType = tenantInfo.GetType();

        foreach (CachedTenantExtensionMethods cached in GetCachedTenantExtensions())
        {
            foreach (MethodInfo rawMethod in cached.ApplyTenantMethods)
            {
                MethodInfo? method = rawMethod;
                ParameterInfo[] ps = rawMethod.GetParameters();
                if (ps.Length != 2 || ps[0].ParameterType != typeof(IServiceProvider))
                {
                    continue;
                }

                if (rawMethod.IsGenericMethodDefinition)
                {
                    if (rawMethod.GetGenericArguments().Length != 1)
                    {
                        continue;
                    }

                    try
                    {
                        method = rawMethod.MakeGenericMethod(tenantInfoType);
                        ps = method.GetParameters();
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[EventConsumerSecuritySimulationModule] Could not specialize generic ApplyTenant '{Type}.{Method}' for '{TenantType}': {Message}",
                            rawMethod.DeclaringType?.FullName,
                            rawMethod.Name,
                            tenantInfoType.FullName,
                            ex.Message);
                        continue;
                    }
                }

                if (!ps[1].ParameterType.IsAssignableFrom(tenantInfoType))
                {
                    continue;
                }

                try
                {
                    object? ret = method.Invoke(null, [scopeServices, tenantInfo]);
                    bool applied = ret is not bool b || b;
                    if (applied)
                    {
                        MethodInfo? clearMethod = cached.ClearTenantMethods.FirstOrDefault(m =>
                            m.DeclaringType == rawMethod.DeclaringType)
                            ?? cached.ClearTenantMethods.FirstOrDefault();

                        if (clearMethod is not null)
                        {
                            clearAction = () =>
                            {
                                try
                                {
                                    clearMethod.Invoke(null, [scopeServices]);
                                }
                                catch (Exception clearEx)
                                {
                                    NullLogger.Instance.LogDebug(
                                        clearEx,
                                        "[EventConsumerSecuritySimulationModule] ClearTenant cleanup failed: {Message}",
                                        clearEx.Message);
                                }
                            };
                        }

                        return true;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] ApplyTenant extension '{Type}.{Method}' threw: {Message}",
                        rawMethod.DeclaringType?.FullName,
                        rawMethod.Name,
                        ex.Message);
                }
            }
        }

        return false;
    }

    private static IEnumerable<CachedTenantExtensionMethods> GetCachedTenantExtensions()
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedExtensionScanAssembly(asmName))
            {
                continue;
            }

            CachedTenantExtensionMethods entry = TenantExtensionCache.GetOrAdd(asm, ScanAssemblyForTenantExtensions);
            if (entry.HasAny)
            {
                yield return entry;
            }
        }
    }

    private static CachedTenantExtensionMethods ScanAssemblyForTenantExtensions(Assembly assembly)
    {
        List<MethodInfo> resolveMethods = [];
        List<MethodInfo> applyMethods = [];
        List<MethodInfo> clearMethods = [];

        IEnumerable<Type> exportedTypes;
        try
        {
            exportedTypes = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            exportedTypes = rtle.Types.OfType<Type>().Where(static t => t.IsPublic);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Skipped scanning assembly '{Assembly}' for tenant extension methods: {Message}",
                assembly.GetName().Name,
                ex.Message);
            return CachedTenantExtensionMethods.Empty;
        }

        foreach (Type type in exportedTypes)
        {
            if (!type.IsAbstract || !type.IsSealed)
            {
                continue;
            }

            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Skipped inspecting static methods on '{Type}': {Message}",
                    type.FullName,
                    ex.Message);
                continue;
            }

            foreach (MethodInfo method in methods)
            {
                ParameterInfo[] ps = method.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(IServiceProvider))
                {
                    continue;
                }

                if (string.Equals(method.Name, "ResolveTenantAsync", StringComparison.Ordinal)
                    && ((ps.Length == 2 && ps[1].ParameterType == typeof(string))
                        || (ps.Length == 3 && ps[1].ParameterType == typeof(string) && ps[2].ParameterType == typeof(CancellationToken))))
                {
                    resolveMethods.Add(method);
                }
                else if (string.Equals(method.Name, "ApplyTenant", StringComparison.Ordinal)
                    && ps.Length == 2
                    && !ps[1].ParameterType.IsPrimitive
                    && ps[1].ParameterType != typeof(string))
                {
                    applyMethods.Add(method);
                }
                else if (string.Equals(method.Name, "ClearTenant", StringComparison.Ordinal)
                    && ps.Length == 1)
                {
                    clearMethods.Add(method);
                }
            }
        }

        return resolveMethods.Count == 0 && applyMethods.Count == 0 && clearMethods.Count == 0
            ? CachedTenantExtensionMethods.Empty
            : new CachedTenantExtensionMethods(resolveMethods, applyMethods, clearMethods);
    }

    private static bool IsExcludedExtensionScanAssembly(string assemblyName)
    {
        return assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "System", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "mscorlib", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "netstandard", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Newtonsoft.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Google.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Grpc.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Npgsql", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Swashbuckle", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ResolvedConsumerContextInitializer(
        object Initializer,
        Type ServiceType,
        object? ResolvedState,
        bool HasResolvedState,
        bool WasInitializedAsync,
        IDisposable? AsyncDisposable,
        Dictionary<string, string?> NullableHeaders,
        Dictionary<string, string> NonNullableHeaders);

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose()
        {
            Action? action = Interlocked.Exchange(ref _onDispose, null);
            action?.Invoke();
        }
    }

    private static string ResolveConsumerGroupName(IConfiguration? config)
    {
        if (config is not null)
        {
            foreach (KeyValuePair<string, string?> entry in config.AsEnumerable())
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
                {
                    continue;
                }

                if (entry.Key.EndsWith(":DefaultGroupName", StringComparison.OrdinalIgnoreCase)
                    || entry.Key.EndsWith(":ConsumerGroup", StringComparison.OrdinalIgnoreCase)
                    || entry.Key.EndsWith(":GroupName", StringComparison.OrdinalIgnoreCase)
                    || entry.Key.EndsWith(":GroupId", StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value.Trim();
                }
            }
        }

        return "security-audit";
    }

    /// <summary>
    /// Generically discovers all registered <c>*ConsumerContextInitializer*</c> / <c>*MessageContextInitializer*</c>
    /// services, synthesizes standard and assembly-discovered message headers, and executes their async resolution
    /// phase (<c>ResolveAsync</c> / <c>InitializeAsync</c>) before synchronous <c>Apply</c> runs in the caller's
    /// <see cref="ExecutionContext"/>.
    /// </summary>
    internal static async Task<List<ResolvedConsumerContextInitializer>> ResolveConsumerContextInitializersAsync(
        IServiceProvider scopeServices,
        IReadOnlyList<ServiceDescriptor> descriptors,
        Guid messageId,
        string? tenantId,
        string? tenantIdentifier,
        string consumerGroup,
        CancellationToken ct)
    {
        List<ResolvedConsumerContextInitializer> resolved = [];
        List<Type> initializerServiceTypes = [];
        HashSet<Type> seenServiceTypes = [];

        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition || IsSystemOrMicrosoftType(desc.ServiceType))
            {
                continue;
            }

            if (!IsConsumerContextInitializerName(desc.ServiceType.Name)
                && !IsConsumerContextInitializerName(desc.ImplementationType?.Name))
            {
                continue;
            }

            if (seenServiceTypes.Add(desc.ServiceType))
            {
                initializerServiceTypes.Add(desc.ServiceType);
            }
        }

        if (initializerServiceTypes.Count == 0)
        {
            return resolved;
        }

        List<(object Instance, Type ServiceType, int Order)> instances = [];
        HashSet<object> seenInstances = new(ReferenceEqualityComparer.Instance);

        foreach (Type serviceType in initializerServiceTypes)
        {
            try
            {
                Type enumerableType = typeof(IEnumerable<>).MakeGenericType(serviceType);
                if (scopeServices.GetService(enumerableType) is System.Collections.IEnumerable resolvedAll)
                {
                    foreach (object? candidate in resolvedAll)
                    {
                        if (candidate is not null && seenInstances.Add(candidate))
                        {
                            instances.Add((candidate, serviceType, TryGetInitializerOrder(candidate)));
                        }
                    }
                }
                else
                {
                    object? single = scopeServices.GetService(serviceType);
                    if (single is not null && seenInstances.Add(single))
                    {
                        instances.Add((single, serviceType, TryGetInitializerOrder(single)));
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not resolve consumer context initializer '{ServiceType}': {Message}",
                    serviceType.FullName,
                    ex.Message);
            }
        }

        if (instances.Count == 0)
        {
            return resolved;
        }

        foreach ((object initializer, Type serviceType, int _) in instances.OrderBy(static x => x.Order))
        {
            Dictionary<string, string?> nullableHeaders = BuildGenericInboundMessageHeaders(
                [initializer.GetType().Assembly, serviceType.Assembly],
                messageId,
                tenantId,
                tenantIdentifier,
                consumerGroup);
            Dictionary<string, string> nonNullableHeaders = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string?> kv in nullableHeaders)
            {
                if (kv.Value is not null)
                {
                    nonNullableHeaders[kv.Key] = kv.Value;
                }
            }

            object? resolvedState = null;
            bool hasResolvedState = false;
            bool wasInitializedAsync = false;
            IDisposable? asyncDisposable = null;

            MethodInfo? resolveMethod = FindBestInitializerResolveMethod(
                initializer.GetType(),
                serviceType,
                scopeServices,
                nullableHeaders,
                nonNullableHeaders,
                ct,
                out object?[]? invokeArgs);

            if (resolveMethod is not null && invokeArgs is not null)
            {
                try
                {
                    object? rawResult = resolveMethod.Invoke(initializer, invokeArgs);
                    (object? unwrapped, bool hasValue) = await UnwrapInitializerTaskResultAsync(rawResult, ct).ConfigureAwait(false);
                    wasInitializedAsync = true;
                    hasResolvedState = hasValue;
                    resolvedState = unwrapped;
                    if (unwrapped is IDisposable disp)
                    {
                        asyncDisposable = disp;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Consumer context initializer '{Type}.{Method}' failed during async resolution: {Message}",
                        initializer.GetType().Name,
                        resolveMethod.Name,
                        (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message);
                    continue;
                }
            }

            resolved.Add(new ResolvedConsumerContextInitializer(
                initializer,
                serviceType,
                resolvedState,
                hasResolvedState,
                wasInitializedAsync,
                asyncDisposable,
                nullableHeaders,
                nonNullableHeaders));
        }

        return resolved;
    }

    /// <summary>
    /// Executes the synchronous <c>Apply</c> phase of all resolved consumer context initializers directly inside the
    /// caller's <see cref="ExecutionContext"/> so <see cref="AsyncLocal{T}"/> ambient state flows into consumer execution,
    /// and registers <c>Cleanup</c>/<c>Clear</c>/<see cref="IDisposable"/> handles for deterministic teardown.
    /// </summary>
    internal static bool ApplyResolvedConsumerContextInitializersSynchronously(
        IServiceProvider scopeServices,
        IReadOnlyList<ResolvedConsumerContextInitializer> resolvedInitializers,
        List<IDisposable> disposables,
        out string? mechanism)
    {
        mechanism = null;
        List<string> appliedNames = [];

        foreach (ResolvedConsumerContextInitializer item in resolvedInitializers)
        {
            if (item.AsyncDisposable is not null)
            {
                disposables.Add(item.AsyncDisposable);
            }

            bool appliedThisInitializer = item.WasInitializedAsync;

            MethodInfo? applyMethod = FindBestInitializerApplyMethod(
                item.Initializer.GetType(),
                item.ServiceType,
                scopeServices,
                item.ResolvedState,
                item.HasResolvedState,
                item.NullableHeaders,
                item.NonNullableHeaders,
                out object?[]? applyArgs);

            if (applyMethod is not null && applyArgs is not null)
            {
                try
                {
                    object? applyResult = applyMethod.Invoke(item.Initializer, applyArgs);
                    if (applyResult is IDisposable disp && !disposables.Contains(disp))
                    {
                        disposables.Add(disp);
                    }

                    appliedThisInitializer = true;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Consumer context initializer '{Type}.{Method}' failed during synchronous Apply: {Message}",
                        item.Initializer.GetType().Name,
                        applyMethod.Name,
                        (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message);
                    continue;
                }
            }

            if (appliedThisInitializer)
            {
                RegisterInitializerCleanup(item.Initializer, item.ServiceType, scopeServices, item.ResolvedState, disposables);
                appliedNames.Add(item.Initializer.GetType().Name);
            }
        }

        if (appliedNames.Count > 0)
        {
            mechanism = string.Join("+", appliedNames.Distinct(StringComparer.Ordinal));
            return true;
        }

        return false;
    }

    private static bool IsConsumerContextInitializerName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return typeName.Contains("ConsumerContextInitializer", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("MessageContextInitializer", StringComparison.OrdinalIgnoreCase);
    }

    private static int TryGetInitializerOrder(object initializer)
    {
        PropertyInfo? orderProp = initializer.GetType().GetProperty("Order", BindingFlags.Public | BindingFlags.Instance);
        if (orderProp is not null && orderProp.CanRead && orderProp.PropertyType == typeof(int))
        {
            try
            {
                if (orderProp.GetValue(initializer) is int order)
                {
                    return order;
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not read Order property on '{Type}': {Message}",
                    initializer.GetType().Name,
                    ex.Message);
            }
        }

        return int.MaxValue;
    }

    internal static Dictionary<string, string?> BuildGenericInboundMessageHeaders(
        IEnumerable<Assembly> assembliesToScan,
        Guid messageId,
        string? tenantId,
        string? tenantIdentifier,
        string consumerGroup)
    {
        string effectiveTenantId = FirstNonEmpty(tenantId, tenantIdentifier, "tenant-a") ?? "tenant-a";
        string effectiveTenantIdentifier = FirstNonEmpty(tenantIdentifier, tenantId, "tenant-a") ?? "tenant-a";
        string effectiveGroup = string.IsNullOrWhiteSpace(consumerGroup) ? "security-audit" : consumerGroup;

        Dictionary<string, string?> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["message-id"] = messageId.ToString("D"),
            ["x-message-id"] = messageId.ToString("D"),
            ["x-tenant-id"] = effectiveTenantId,
            ["x-site-code"] = effectiveTenantIdentifier,
            ["correlation-id"] = messageId.ToString("N"),
            ["group"] = effectiveGroup
        };

        HashSet<Assembly> visitedAssemblies = [];
        foreach (Assembly assembly in assembliesToScan)
        {
            if (assembly.IsDynamic || !visitedAssemblies.Add(assembly))
            {
                continue;
            }

            string? asmName = assembly.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedExtensionScanAssembly(asmName))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not scan header types in assembly '{Assembly}': {Message}",
                    asmName,
                    ex.Message);
                continue;
            }

            foreach (Type type in types)
            {
                if (!type.Name.Contains("Header", StringComparison.OrdinalIgnoreCase)
                    || type.Name.StartsWith('<'))
                {
                    continue;
                }

                foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
                {
                    if (field.FieldType != typeof(string))
                    {
                        continue;
                    }

                    try
                    {
                        if (field.GetValue(null) is string headerKey && !string.IsNullOrWhiteSpace(headerKey))
                        {
                            string? mappedValue = MapDiscoveredHeaderValue(
                                field.Name,
                                headerKey,
                                messageId,
                                effectiveTenantId,
                                effectiveTenantIdentifier,
                                effectiveGroup);
                            if (mappedValue is not null)
                            {
                                headers[headerKey] = mappedValue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[EventConsumerSecuritySimulationModule] Could not read header field '{Type}.{Field}': {Message}",
                            type.Name,
                            field.Name,
                            ex.Message);
                    }
                }

                foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
                {
                    if (prop.PropertyType != typeof(string) || !prop.CanRead || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    try
                    {
                        if (prop.GetValue(null) is string headerKey && !string.IsNullOrWhiteSpace(headerKey))
                        {
                            string? mappedValue = MapDiscoveredHeaderValue(
                                prop.Name,
                                headerKey,
                                messageId,
                                effectiveTenantId,
                                effectiveTenantIdentifier,
                                effectiveGroup);
                            if (mappedValue is not null)
                            {
                                headers[headerKey] = mappedValue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[EventConsumerSecuritySimulationModule] Could not read header property '{Type}.{Prop}': {Message}",
                            type.Name,
                            prop.Name,
                            ex.Message);
                    }
                }
            }
        }

        return headers;
    }

    private static string? MapDiscoveredHeaderValue(
        string memberName,
        string headerKey,
        Guid messageId,
        string tenantId,
        string tenantIdentifier,
        string consumerGroup)
    {
        if (memberName.Contains("Site", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("site", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("TenantIdentifier", StringComparison.OrdinalIgnoreCase))
        {
            return tenantIdentifier;
        }

        if (memberName.Contains("Tenant", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("tenant", StringComparison.OrdinalIgnoreCase))
        {
            return tenantId;
        }

        if (memberName.Contains("Correlation", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("corr", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("Trace", StringComparison.OrdinalIgnoreCase))
        {
            return messageId.ToString("N");
        }

        if (memberName.Contains("Group", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("group", StringComparison.OrdinalIgnoreCase))
        {
            return consumerGroup;
        }

        bool isMessageIdToken =
            memberName.Contains("MsgId", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("MessageId", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("MessageKey", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("Uid", StringComparison.OrdinalIgnoreCase)
            || memberName.Contains("EventId", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("msg-id", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("msg-uid", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("message-id", StringComparison.OrdinalIgnoreCase)
            || headerKey.Contains("event-id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Key", StringComparison.OrdinalIgnoreCase)
            || (memberName.Contains("Id", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("User", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("Session", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("Span", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("Parent", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("Client", StringComparison.OrdinalIgnoreCase)
                && !memberName.Contains("App", StringComparison.OrdinalIgnoreCase));

        return isMessageIdToken ? messageId.ToString("D") : null;
    }

    private static List<MethodInfo> FindCandidateInitializerMethods(Type implType, Type serviceType, params string[] methodNames)
    {
        List<MethodInfo> matches = [];
        HashSet<MethodInfo> seen = [];

        foreach (string methodName in methodNames)
        {
            CollectMethodsByName(implType, methodName, matches, seen);
            if (serviceType != implType)
            {
                CollectMethodsByName(serviceType, methodName, matches, seen);
            }
        }

        return matches;
    }

    private static void CollectMethodsByName(
        Type candidateType,
        string methodName,
        List<MethodInfo> matches,
        HashSet<MethodInfo> seen)
    {
        foreach (MethodInfo method in candidateType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (string.Equals(method.Name, methodName, StringComparison.OrdinalIgnoreCase)
                && seen.Add(method))
            {
                matches.Add(method);
            }
        }
    }

    private static MethodInfo? FindBestInitializerResolveMethod(
        Type implType,
        Type serviceType,
        IServiceProvider scopeServices,
        Dictionary<string, string?> nullableHeaders,
        Dictionary<string, string> nonNullableHeaders,
        CancellationToken ct,
        out object?[]? invokeArgs)
    {
        invokeArgs = null;
        List<MethodInfo> candidates = FindCandidateInitializerMethods(
            implType,
            serviceType,
            "ResolveAsync",
            "InitializeAsync",
            "Resolve");

        foreach (MethodInfo method in candidates)
        {
            if (TryBindInitializerMethodArguments(
                    method,
                    scopeServices,
                    nullableHeaders,
                    nonNullableHeaders,
                    resolvedState: null,
                    hasResolvedState: false,
                    ct,
                    out object?[]? args))
            {
                invokeArgs = args;
                return method;
            }
        }

        return null;
    }

    private static MethodInfo? FindBestInitializerApplyMethod(
        Type implType,
        Type serviceType,
        IServiceProvider scopeServices,
        object? resolvedState,
        bool hasResolvedState,
        Dictionary<string, string?> nullableHeaders,
        Dictionary<string, string> nonNullableHeaders,
        out object?[]? invokeArgs)
    {
        invokeArgs = null;
        List<MethodInfo> candidates = FindCandidateInitializerMethods(implType, serviceType, "Apply");

        foreach (MethodInfo method in candidates)
        {
            if (TryBindInitializerMethodArguments(
                    method,
                    scopeServices,
                    nullableHeaders,
                    nonNullableHeaders,
                    resolvedState,
                    hasResolvedState,
                    CancellationToken.None,
                    out object?[]? args))
            {
                invokeArgs = args;
                return method;
            }
        }

        return null;
    }

    private static bool TryBindInitializerMethodArguments(
        MethodInfo method,
        IServiceProvider scopeServices,
        Dictionary<string, string?> nullableHeaders,
        Dictionary<string, string> nonNullableHeaders,
        object? resolvedState,
        bool hasResolvedState,
        CancellationToken ct,
        out object?[]? args)
    {
        ParameterInfo[] parameters = method.GetParameters();
        object?[] bound = new object?[parameters.Length];

        for (int i = 0; i < parameters.Length; i++)
        {
            ParameterInfo p = parameters[i];
            Type pType = p.ParameterType;

            if (pType == typeof(CancellationToken))
            {
                bound[i] = ct;
            }
            else if (pType == typeof(IServiceProvider))
            {
                bound[i] = scopeServices;
            }
            else if (pType != typeof(object) && pType.IsAssignableFrom(typeof(Dictionary<string, string?>)))
            {
                bound[i] = nullableHeaders;
            }
            else if (pType != typeof(object) && pType.IsAssignableFrom(typeof(Dictionary<string, string>)))
            {
                bound[i] = nonNullableHeaders;
            }
            else if (hasResolvedState && resolvedState is not null && pType.IsAssignableFrom(resolvedState.GetType()))
            {
                bound[i] = resolvedState;
            }
            else if (hasResolvedState && resolvedState is null && (!pType.IsValueType || Nullable.GetUnderlyingType(pType) is not null))
            {
                bound[i] = null;
            }
            else if (p.HasDefaultValue)
            {
                bound[i] = p.DefaultValue;
            }
            else
            {
                args = null;
                return false;
            }
        }

        args = bound;
        return true;
    }

    private static async Task<(object? Result, bool HasValue)> UnwrapInitializerTaskResultAsync(object? rawResult, CancellationToken ct)
    {
        if (rawResult is null)
        {
            return (null, false);
        }

        if (rawResult is Task task)
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
            Type taskType = task.GetType();
            if (taskType.IsGenericType)
            {
                PropertyInfo? resultProp = taskType.GetProperty("Result");
                if (resultProp is not null && !string.Equals(resultProp.PropertyType.Name, "VoidTaskResult", StringComparison.Ordinal))
                {
                    return (resultProp.GetValue(task), true);
                }
            }

            return (null, false);
        }

        if (rawResult is ValueTask valueTask)
        {
            await valueTask.AsTask().WaitAsync(ct).ConfigureAwait(false);
            return (null, false);
        }

        Type rawType = rawResult.GetType();
        if (rawType.IsGenericType && rawType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            MethodInfo? asTaskMethod = rawType.GetMethod("AsTask", Type.EmptyTypes);
            if (asTaskMethod?.Invoke(rawResult, null) is Task vtTask)
            {
                await vtTask.WaitAsync(ct).ConfigureAwait(false);
                PropertyInfo? resultProp = vtTask.GetType().GetProperty("Result");
                return (resultProp?.GetValue(vtTask), true);
            }
        }

        return (rawResult, true);
    }

    private static void RegisterInitializerCleanup(
        object initializer,
        Type serviceType,
        IServiceProvider scopeServices,
        object? resolvedState,
        List<IDisposable> disposables)
    {
        List<MethodInfo> cleanupMethods = FindCandidateInitializerMethods(initializer.GetType(), serviceType, "Cleanup", "Clear");
        foreach (MethodInfo cleanup in cleanupMethods)
        {
            ParameterInfo[] ps = cleanup.GetParameters();
            object?[]? cleanupArgs = null;

            if (ps.Length == 0)
            {
                cleanupArgs = [];
            }
            else if (ps.Length == 1)
            {
                Type pType = ps[0].ParameterType;
                if (pType == typeof(IServiceProvider))
                {
                    cleanupArgs = [scopeServices];
                }
                else if (resolvedState is not null && pType.IsAssignableFrom(resolvedState.GetType()))
                {
                    cleanupArgs = [resolvedState];
                }
                else if (resolvedState is null && (!pType.IsValueType || Nullable.GetUnderlyingType(pType) is not null))
                {
                    cleanupArgs = [null];
                }
            }

            if (cleanupArgs is null)
            {
                continue;
            }

            disposables.Add(new ActionDisposable(() =>
            {
                try
                {
                    _ = cleanup.Invoke(initializer, cleanupArgs);
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Consumer context initializer '{Type}.{Method}' cleanup failed: {Message}",
                        initializer.GetType().Name,
                        cleanup.Name,
                        (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message);
                }
            }));
            return;
        }
    }

    /// <summary>
    /// Generically discovers and populates any registered ambient inbound-message or inbox context accessor
    /// (<c>*InboundMessage*Accessor*</c>, <c>*MessageContext*Accessor*</c>, <c>*InboxContext*</c>,
    /// <c>*ConsumeContext*Accessor*</c>, or direct scoped <c>InboundMessage</c>/<c>CurrentInboundMessage</c>/<c>InboxMessageContext</c>)
    /// inside a scoped <see cref="IServiceProvider"/> so inbox-guarded consumers can proceed beyond ambient message presence checks.
    /// </summary>
    internal static bool TryBootstrapInboundMessageContextInScope(
        IServiceProvider scopeServices,
        IReadOnlyList<ServiceDescriptor> descriptors,
        Guid messageId,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables,
        out string? mechanism)
        => TryBootstrapInboundMessageContextInScope(
            scopeServices,
            descriptors,
            messageId,
            tenantId,
            tenantIdentifier,
            consumerGroup: "security-audit",
            disposables,
            out mechanism);

    internal static bool TryBootstrapInboundMessageContextInScope(
        IServiceProvider scopeServices,
        IReadOnlyList<ServiceDescriptor> descriptors,
        Guid messageId,
        string? tenantId,
        string? tenantIdentifier,
        string consumerGroup,
        List<IDisposable> disposables,
        out string? mechanism)
    {
        mechanism = null;
        List<string> bootstrappedNames = [];
        HashSet<object> touched = new(ReferenceEqualityComparer.Instance);
        string effectiveGroup = string.IsNullOrWhiteSpace(consumerGroup) ? "security-audit" : consumerGroup;

        foreach (ServiceDescriptor desc in descriptors)
        {
            if (desc.IsKeyedService || desc.ServiceType.IsGenericTypeDefinition || IsSystemOrMicrosoftType(desc.ServiceType))
            {
                continue;
            }

            if (!IsInboundMessageAccessorName(desc.ServiceType.Name)
                && !IsInboundMessageAccessorName(desc.ImplementationType?.Name))
            {
                continue;
            }

            try
            {
                object? accessor = scopeServices.GetService(desc.ServiceType);
                if (accessor is null || !touched.Add(accessor))
                {
                    continue;
                }

                if (HasPopulatedInboundMessage(accessor))
                {
                    continue;
                }

                if (TryPopulateInboundMessageAccessor(accessor, messageId, effectiveGroup, tenantId, tenantIdentifier, disposables))
                {
                    bootstrappedNames.Add(desc.ServiceType.Name);
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not bootstrap inbound message accessor '{ServiceType}': {Message}",
                    desc.ServiceType.FullName,
                    ex.Message);
            }
        }

        if (bootstrappedNames.Count > 0)
        {
            mechanism = string.Join("+", bootstrappedNames.Distinct(StringComparer.Ordinal));
            return true;
        }

        return false;
    }

    private static bool HasPopulatedInboundMessage(object accessor)
    {
        Type accessorType = accessor.GetType();
        foreach (string keyPropName in new[] { "Key", "MessageId", "EventId" })
        {
            PropertyInfo? prop = accessorType.GetProperty(keyPropName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            try
            {
                object? val = prop.GetValue(accessor);
                if (val is string s && !string.IsNullOrWhiteSpace(s))
                {
                    return true;
                }

                if (val is Guid g && g != Guid.Empty)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not inspect '{Prop}' on '{Type}': {Message}",
                    keyPropName,
                    accessorType.Name,
                    ex.Message);
            }
        }

        return false;
    }

    private static bool IsInboundMessageAccessorName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        if (typeName.Contains("Repository", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Store", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Handler", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Consumer", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Validator", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Factory", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Serializer", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Initializer", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Publisher", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(typeName, "InboundMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "IInboundMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "CurrentInboundMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "ICurrentInboundMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "InboxMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeName, "IInboxMessage", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("InboxMessageContext", StringComparison.OrdinalIgnoreCase)
            || (typeName.Contains("InboundMessage", StringComparison.OrdinalIgnoreCase)
                && (typeName.Contains("Accessor", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Context", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Carrier", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("Holder", StringComparison.OrdinalIgnoreCase)))
            || (typeName.Contains("MessageContext", StringComparison.OrdinalIgnoreCase)
                && typeName.Contains("Accessor", StringComparison.OrdinalIgnoreCase))
            || typeName.Contains("InboxContext", StringComparison.OrdinalIgnoreCase)
            || (typeName.Contains("ConsumeContext", StringComparison.OrdinalIgnoreCase)
                && typeName.Contains("Accessor", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryPopulateInboundMessageAccessor(
        object accessor,
        Guid messageId,
        string consumerGroup,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        Type accessorType = accessor.GetType();
        string messageKey = messageId.ToString("D");
        string defaultGroup = string.IsNullOrWhiteSpace(consumerGroup) ? "security-audit" : consumerGroup;
        bool populated = false;

        // 1. Writable message/context properties on the accessor
        foreach (string propName in new[] { "Current", "InboundMessage", "Message", "Context", "MessageContext", "ConsumeContext" })
        {
            PropertyInfo? prop = accessorType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanWrite || prop.SetMethod?.IsPublic != true)
            {
                continue;
            }

            object? msgInstance = SynthesizeInboundMessageObject(
                prop.PropertyType,
                accessorType.Assembly,
                messageId,
                defaultGroup,
                tenantId,
                tenantIdentifier);

            if (msgInstance is not null)
            {
                prop.SetValue(accessor, msgInstance);
                populated = true;
            }
        }

        // 2. Setter / scope methods (Set, SetCurrent, SetMessage, SetInboundMessage, SetContext, BeginScope, Use, Push)
        if (!populated)
        {
            foreach (MethodInfo method in accessorType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.IsSpecialName || method.IsGenericMethod)
                {
                    continue;
                }

                if (!string.Equals(method.Name, "Set", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "SetCurrent", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "SetMessage", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "SetInboundMessage", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "SetContext", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "BeginScope", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "Use", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method.Name, "Push", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ParameterInfo[] ps = method.GetParameters();
                if (ps.Length == 1 && !ps[0].ParameterType.IsPrimitive && ps[0].ParameterType != typeof(string))
                {
                    object? msgInstance = SynthesizeInboundMessageObject(
                        ps[0].ParameterType,
                        accessorType.Assembly,
                        messageId,
                        defaultGroup,
                        tenantId,
                        tenantIdentifier);
                    if (msgInstance is not null)
                    {
                        object? ret = method.Invoke(accessor, [msgInstance]);
                        if (ret is IDisposable disp)
                        {
                            disposables.Add(disp);
                        }

                        populated = true;
                        break;
                    }
                }
                else if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string))
                {
                    object? ret = method.Invoke(accessor, [messageKey, defaultGroup]);
                    if (ret is IDisposable disp)
                    {
                        disposables.Add(disp);
                    }

                    populated = true;
                    break;
                }
                else if (ps.Length is >= 2 and <= 4)
                {
                    object?[] synthesizedArgs = new object?[ps.Length];
                    bool allSatisfied = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        object? val = SynthesizeInboundMessageValue(
                            ps[i].Name ?? string.Empty,
                            ps[i].ParameterType,
                            messageId,
                            defaultGroup,
                            tenantId,
                            tenantIdentifier);
                        if (val is not null && ps[i].ParameterType.IsAssignableFrom(val.GetType()))
                        {
                            synthesizedArgs[i] = val;
                        }
                        else if (ps[i].HasDefaultValue)
                        {
                            synthesizedArgs[i] = ps[i].DefaultValue;
                        }
                        else
                        {
                            allSatisfied = false;
                            break;
                        }
                    }

                    if (allSatisfied)
                    {
                        object? ret = method.Invoke(accessor, synthesizedArgs);
                        if (ret is IDisposable disp)
                        {
                            disposables.Add(disp);
                        }

                        populated = true;
                        break;
                    }
                }
            }
        }

        // 3. Direct scalar properties on the context object itself (e.g. IInboxContext / InboundMessage with Key/MessageId/Group/TenantId)
        if (!populated)
        {
            populated = PopulateInboundMessageScalarProperties(accessor, messageId, defaultGroup, tenantId, tenantIdentifier);
        }

        return populated;
    }

    private static object? SynthesizeInboundMessageObject(
        Type targetType,
        Assembly preferredAssembly,
        Guid messageId,
        string group,
        string? tenantId,
        string? tenantIdentifier)
    {
        Type? concreteType = FindConcreteImplementation(targetType, preferredAssembly, tenantInfoType: null);
        if (concreteType is not null)
        {
            object? instance = InstantiateInboundMessageConcrete(concreteType, messageId, group, tenantId, tenantIdentifier);
            if (instance is not null)
            {
                _ = PopulateInboundMessageScalarProperties(instance, messageId, group, tenantId, tenantIdentifier);
                return instance;
            }
        }

        if (targetType.IsInterface)
        {
            return FakeInboundMessageProxy.Create(targetType, messageId, group, tenantId, tenantIdentifier);
        }

        return null;
    }

    private static object? InstantiateInboundMessageConcrete(
        Type concreteType,
        Guid messageId,
        string group,
        string? tenantId,
        string? tenantIdentifier)
    {
        try
        {
            ConstructorInfo? emptyCtor = concreteType.GetConstructor(Type.EmptyTypes);
            if (emptyCtor is not null)
            {
                return emptyCtor.Invoke(null);
            }

            ConstructorInfo? shortestCtor = concreteType
                .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderBy(static c => c.GetParameters().Length)
                .FirstOrDefault();

            if (shortestCtor is null)
            {
                return null;
            }

            ParameterInfo[] ps = shortestCtor.GetParameters();
            object?[] args = new object?[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                args[i] = SynthesizeInboundMessageValue(
                    ps[i].Name ?? string.Empty,
                    ps[i].ParameterType,
                    messageId,
                    group,
                    tenantId,
                    tenantIdentifier);
            }

            return shortestCtor.Invoke(args);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not instantiate inbound message type '{Type}': {Message}",
                concreteType.FullName,
                ex.Message);
            return null;
        }
    }

    private static bool PopulateInboundMessageScalarProperties(
        object instance,
        Guid messageId,
        string group,
        string? tenantId,
        string? tenantIdentifier)
    {
        bool anySet = false;
        Type type = instance.GetType();
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (!IsRecognizedInboundMessageMember(prop.Name))
            {
                continue;
            }

            object? val = SynthesizeInboundMessageValue(prop.Name, prop.PropertyType, messageId, group, tenantId, tenantIdentifier);
            if (val is not null && prop.PropertyType.IsAssignableFrom(val.GetType()))
            {
                try
                {
                    prop.SetValue(instance, val);
                    anySet = true;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Skipped setting inbound message property '{Prop}' on '{Type}': {Message}",
                        prop.Name,
                        type.Name,
                        ex.Message);
                }
            }
        }

        return anySet;
    }

    private static bool IsRecognizedInboundMessageMember(string memberName)
    {
        return string.Equals(memberName, "Key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "MessageId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "EventId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "CorrelationId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Group", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "ConsumerGroup", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Topic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Name", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "TenantId", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "SiteCode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "TenantIdentifier", StringComparison.OrdinalIgnoreCase)
            || string.Equals(memberName, "Headers", StringComparison.OrdinalIgnoreCase);
    }

    private static object? SynthesizeInboundMessageValue(
        string name,
        Type targetType,
        Guid messageId,
        string group,
        string? tenantId,
        string? tenantIdentifier)
    {
        Type effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        string effectiveTenant = FirstNonEmpty(tenantId, tenantIdentifier, "tenant-a") ?? "tenant-a";
        string effectiveIdentifier = FirstNonEmpty(tenantIdentifier, tenantId, "tenant-a") ?? "tenant-a";

        if (effectiveType == typeof(string))
        {
            if (string.Equals(name, "Key", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MessageId", StringComparison.OrdinalIgnoreCase)
                || name.Contains("EventId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Id", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CorrelationId", StringComparison.OrdinalIgnoreCase))
            {
                return messageId.ToString("D");
            }

            if (name.Contains("Group", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Topic", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Queue", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Name", StringComparison.OrdinalIgnoreCase))
            {
                return group;
            }

            if (name.Contains("SiteCode", StringComparison.OrdinalIgnoreCase)
                || name.Contains("TenantIdentifier", StringComparison.OrdinalIgnoreCase)
                || name.Contains("TerminalCode", StringComparison.OrdinalIgnoreCase))
            {
                return effectiveIdentifier;
            }

            if (name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
            {
                return effectiveTenant;
            }

            return group;
        }

        if (effectiveType == typeof(Guid))
        {
            return messageId;
        }

        if (effectiveType == typeof(DateTime))
        {
            return DateTime.UtcNow;
        }

        if (effectiveType == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UtcNow;
        }

        if (effectiveType == typeof(byte[]))
        {
            return "{}"u8.ToArray();
        }

        if (targetType.IsAssignableFrom(typeof(Dictionary<string, string>)))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["MessageId"] = messageId.ToString("D"),
                ["Group"] = group,
                ["TenantId"] = effectiveTenant
            };
        }

        return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
    }

    private static bool TryPopulateMultiTenantSetter(
        object setter,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        Type setterType = setter.GetType();
        bool changed = false;

        // 1. Check writable MultiTenantContext / TenantContext / Current property
        foreach (string propName in new[] { "MultiTenantContext", "TenantContext", "Current" })
        {
            PropertyInfo? prop = setterType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || !prop.CanWrite || prop.SetMethod?.IsPublic != true)
            {
                continue;
            }

            // Do not overwrite if already populated with a tenant (e.g. by ApplyTenant)
            if (prop.CanRead && HasPopulatedTenantProperty(prop.GetValue(setter)))
            {
                return true;
            }

            object? contextInstance = CreateMultiTenantContextInstance(prop.PropertyType, setterType.Assembly, tenantInfo, tenantId, tenantIdentifier);
            if (contextInstance is not null)
            {
                prop.SetValue(setter, contextInstance);
                changed = true;
            }
        }

        // 2. Check SetTenant / SetMultiTenantContext / SetContext methods
        foreach (MethodInfo method in setterType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetMultiTenantContext", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetContext", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length != 1)
            {
                continue;
            }

            Type paramType = ps[0].ParameterType;
            object? arg = null;
            if (paramType == typeof(string) && !string.IsNullOrWhiteSpace(tenantId))
            {
                arg = tenantId;
            }
            else if (tenantInfo is not null && paramType.IsAssignableFrom(tenantInfo.GetType()))
            {
                arg = tenantInfo;
            }
            else if (!paramType.IsPrimitive && paramType != typeof(string))
            {
                arg = CreateMultiTenantContextInstance(paramType, setterType.Assembly, tenantInfo, tenantId, tenantIdentifier);
            }

            if (arg is not null)
            {
                object? ret = method.Invoke(setter, [arg]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
        }

        // 3. Fallback writable TenantInfo / TenantId properties
        if (!changed)
        {
            changed = TryPopulateStandardTenantContext(setter, tenantInfo, tenantId, tenantIdentifier, disposables);
        }

        return changed;
    }

    private static bool TryPopulateWorkContextAccessor(
        object accessor,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier)
    {
        if (string.IsNullOrWhiteSpace(tenantId) && string.IsNullOrWhiteSpace(tenantIdentifier) && tenantInfo is null)
        {
            return false;
        }

        Type accessorType = accessor.GetType();
        foreach (string propName in new[] { "WorkContext", "Current" })
        {
            PropertyInfo? prop = accessorType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null)
            {
                continue;
            }

            object? existing = prop.CanRead ? prop.GetValue(accessor) : null;
            if (HasPopulatedTenantProperty(existing))
            {
                return true;
            }

            if (prop.CanWrite && prop.SetMethod?.IsPublic == true)
            {
                object? workCtx = CreateWorkContextInstance(prop.PropertyType, accessorType.Assembly, tenantInfo, tenantId, tenantIdentifier);
                if (workCtx is not null)
                {
                    prop.SetValue(accessor, workCtx);
                    return true;
                }
            }
        }

        // Try SetWorkContext / SetTenant / SetCurrent methods
        foreach (MethodInfo method in accessorType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod || method.GetParameters().Length != 1)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetWorkContext", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetCurrent", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Type paramType = method.GetParameters()[0].ParameterType;
            object? arg = paramType == typeof(string)
                ? FirstNonEmpty(tenantId, tenantIdentifier)
                : (tenantInfo is not null && paramType.IsAssignableFrom(tenantInfo.GetType())
                    ? tenantInfo
                    : CreateWorkContextInstance(paramType, accessorType.Assembly, tenantInfo, tenantId, tenantIdentifier));

            if (arg is not null)
            {
                method.Invoke(accessor, [arg]);
                return true;
            }
        }

        return false;
    }

    private static bool TryPopulateStandardTenantContext(
        object service,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier,
        List<IDisposable> disposables)
    {
        if (string.IsNullOrWhiteSpace(tenantId) && string.IsNullOrWhiteSpace(tenantIdentifier) && tenantInfo is null)
        {
            return false;
        }

        Type serviceType = service.GetType();
        bool changed = false;

        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (!string.Equals(method.Name, "SetTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetTenantId", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "SetCurrentTenant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(method.Name, "Change", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == typeof(string) && !string.IsNullOrWhiteSpace(tenantId))
            {
                object? ret = method.Invoke(service, [tenantId]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
            else if (ps.Length == 1 && tenantInfo is not null && ps[0].ParameterType.IsAssignableFrom(tenantInfo.GetType()))
            {
                object? ret = method.Invoke(service, [tenantInfo]);
                if (ret is IDisposable disp)
                {
                    disposables.Add(disp);
                }

                changed = true;
            }
        }

        if (tenantInfo is not null)
        {
            PropertyInfo? tenantInfoProp = serviceType.GetProperty("TenantInfo", BindingFlags.Public | BindingFlags.Instance);
            if (tenantInfoProp is not null
                && tenantInfoProp.CanWrite
                && tenantInfoProp.SetMethod?.IsPublic == true
                && tenantInfoProp.PropertyType.IsAssignableFrom(tenantInfo.GetType()))
            {
                tenantInfoProp.SetValue(service, tenantInfo);
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            foreach (string propName in new[] { "TenantId", "CurrentTenantId" })
            {
                PropertyInfo? prop = serviceType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (prop is not null && prop.CanWrite && prop.SetMethod?.IsPublic == true && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(service, tenantId);
                    changed = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(tenantIdentifier))
        {
            foreach (string propName in new[] { "TenantIdentifier", "SiteCode", "TerminalCode" })
            {
                PropertyInfo? prop = serviceType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (prop is not null && prop.CanWrite && prop.SetMethod?.IsPublic == true && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(service, tenantIdentifier);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool HasPopulatedTenantProperty(object? container)
    {
        if (container is null)
        {
            return false;
        }

        Type t = container.GetType();
        foreach (string name in new[] { "TenantInfo", "Tenant" })
        {
            PropertyInfo? prop = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop is not null && prop.CanRead && prop.GetValue(container) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static object? CreateMultiTenantContextInstance(
        Type targetType,
        Assembly setterAssembly,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier)
    {
        Type? concreteType = FindConcreteImplementation(targetType, setterAssembly, tenantInfo?.GetType());
        if (concreteType is not null)
        {
            object? instance = InstantiateWithTenant(concreteType, tenantInfo);
            if (instance is not null)
            {
                SetPropertyIfWritable(instance, "TenantInfo", tenantInfo);
                SetPropertyIfWritable(instance, "TenantId", tenantId);
                SetPropertyIfWritable(instance, "Identifier", tenantIdentifier);
                return instance;
            }
        }

        if (targetType.IsInterface)
        {
            return FakeTenantObjectProxy.Create(targetType, tenantInfo, tenantId, tenantIdentifier);
        }

        return null;
    }

    private static object? CreateWorkContextInstance(
        Type targetType,
        Assembly accessorAssembly,
        object? tenantInfo,
        string? tenantId,
        string? tenantIdentifier)
    {
        if (targetType.IsInterface)
        {
            return FakeTenantObjectProxy.Create(targetType, tenantInfo, tenantId, tenantIdentifier);
        }

        Type? concreteType = FindConcreteImplementation(targetType, accessorAssembly, tenantInfo?.GetType());
        if (concreteType is not null)
        {
            object? instance = InstantiateWithTenant(concreteType, tenantInfo);
            if (instance is not null)
            {
                PropertyInfo? tenantProp = concreteType.GetProperty("Tenant", BindingFlags.Public | BindingFlags.Instance);
                if (tenantProp is not null && tenantProp.CanWrite && tenantProp.SetMethod?.IsPublic == true)
                {
                    object? tenantVal = tenantInfo is not null && tenantProp.PropertyType.IsAssignableFrom(tenantInfo.GetType())
                        ? tenantInfo
                        : (tenantProp.PropertyType.IsInterface
                            ? FakeTenantObjectProxy.Create(tenantProp.PropertyType, tenantInfo, tenantId, tenantIdentifier)
                            : null);
                    if (tenantVal is not null)
                    {
                        tenantProp.SetValue(instance, tenantVal);
                    }
                }

                return instance;
            }
        }

        return null;
    }

    private static Type? FindConcreteImplementation(Type targetType, Assembly preferredAssembly, Type? tenantInfoType)
    {
        if (!targetType.IsAbstract && !targetType.IsInterface && !targetType.IsGenericTypeDefinition)
        {
            return targetType;
        }

        HashSet<Assembly> assemblies = [targetType.Assembly, preferredAssembly];
        if (tenantInfoType is not null)
        {
            assemblies.Add(tenantInfoType.Assembly);
        }

        foreach (Assembly asm in assemblies)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[EventConsumerSecuritySimulationModule] Could not enumerate types in '{Assembly}': {Message}",
                    asm.GetName().Name,
                    ex.Message);
                continue;
            }

            foreach (Type candidate in types)
            {
                if (candidate.IsAbstract || candidate.IsInterface)
                {
                    continue;
                }

                if (!candidate.IsGenericTypeDefinition && targetType.IsAssignableFrom(candidate))
                {
                    return candidate;
                }

                if (candidate.IsGenericTypeDefinition
                    && tenantInfoType is not null
                    && candidate.GetGenericArguments().Length == 1)
                {
                    try
                    {
                        Type closed = candidate.MakeGenericType(tenantInfoType);
                        if (targetType.IsAssignableFrom(closed))
                        {
                            return closed;
                        }
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[EventConsumerSecuritySimulationModule] Could not close generic type '{Type}' with '{Arg}': {Message}",
                            candidate.FullName,
                            tenantInfoType.FullName,
                            ex.Message);
                    }
                }
            }
        }

        return null;
    }

    private static object? InstantiateWithTenant(Type concreteType, object? tenantInfo)
    {
        try
        {
            if (tenantInfo is not null)
            {
                ConstructorInfo? tenantCtor = concreteType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(c =>
                        c.GetParameters().Length == 1
                        && c.GetParameters()[0].ParameterType.IsAssignableFrom(tenantInfo.GetType()));
                if (tenantCtor is not null)
                {
                    return tenantCtor.Invoke([tenantInfo]);
                }
            }

            ConstructorInfo? emptyCtor = concreteType.GetConstructor(Type.EmptyTypes);
            return emptyCtor?.Invoke(null);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[EventConsumerSecuritySimulationModule] Could not instantiate '{Type}': {Message}",
                concreteType.FullName,
                ex.Message);
            return null;
        }
    }

    private static void SetPropertyIfWritable(object instance, string propertyName, object? value)
    {
        if (value is null)
        {
            return;
        }

        PropertyInfo? prop = instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        if (prop is not null
            && prop.CanWrite
            && prop.SetMethod?.IsPublic == true
            && prop.PropertyType.IsAssignableFrom(value.GetType()))
        {
            prop.SetValue(instance, value);
        }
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

    private static bool IsSystemOrMicrosoftType(Type type)
    {
        string fullName = type.FullName ?? type.Name;
        return fullName.StartsWith("System.", StringComparison.Ordinal)
            || fullName.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    private static Exception GetRootException(Exception ex)
    {
        Exception current = ex;
        while (current.InnerException is not null)
        {
            current = current.InnerException;
        }

        return current;
    }

    private static string FormatPhaseException(string phaseLabel, Exception ex, IConfiguration? configuration)
    {
        string summary = FormatRootException(ex, configuration);
        if (summary.StartsWith("ServiceRegistrationGap(", StringComparison.Ordinal))
        {
            const string separator = " — ";
            int sepIdx = summary.IndexOf(separator, StringComparison.Ordinal);
            if (sepIdx >= 0)
            {
                return $"{summary[..sepIdx]}{separator}[{phaseLabel}] {summary[(sepIdx + separator.Length)..]}";
            }

            return $"{summary} [{phaseLabel}]";
        }

        return $"{phaseLabel}: {summary}";
    }

    private static string FormatRootException(Exception ex, IConfiguration? configuration = null)
    {
        return RuntimeFailureClassifier.FormatUntruncatedDiSummary(ex, configuration);
    }

    private static bool IsUnhandledPoisonPillCrash(Exception ex)
    {
        return ex is NullReferenceException
            or IndexOutOfRangeException
            or FormatException
            or DivideByZeroException
            or KeyNotFoundException
            or InvalidCastException;
    }

    private static bool IsTenantGuardException(Exception exception, out Exception matchedException)
    {
        Exception rootEx = GetRootException(exception);
        if (MatchesTenantGuard(rootEx))
        {
            matchedException = rootEx;
            return true;
        }

        Exception? current = exception;
        int depth = 0;
        while (current is not null && depth++ < 16)
        {
            if (MatchesTenantGuard(current))
            {
                matchedException = current;
                return true;
            }

            current = current.InnerException;
        }

        matchedException = rootEx;
        return false;
    }

    private static bool MatchesTenantGuard(Exception ex)
    {
        string typeName = ex.GetType().Name;
        string message = ex.Message ?? string.Empty;
        return typeName.Contains("Tenant", StringComparison.OrdinalIgnoreCase)
            || message.Contains("TENANT_MISMATCH", StringComparison.OrdinalIgnoreCase)
            || message.Contains("tenant", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedFrameworkType(Type type)
    {
        string fullName = type.FullName ?? type.Name;
        if (fullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
            || fullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string prefix in ExcludedNamespacePrefixes)
        {
            if (fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }

    private enum PayloadKind
    {
        PoisonPill,
        ValidSample
    }

    private sealed record CachedTenantExtensionMethods(
        IReadOnlyList<MethodInfo> ResolveTenantMethods,
        IReadOnlyList<MethodInfo> ApplyTenantMethods,
        IReadOnlyList<MethodInfo> ClearTenantMethods)
    {
        public static CachedTenantExtensionMethods Empty { get; } = new([], [], []);

        public bool HasAny => ResolveTenantMethods.Count > 0 || ApplyTenantMethods.Count > 0 || ClearTenantMethods.Count > 0;
    }

    private sealed record ConfiguredTenantEntry(string? Id, string? Identifier);

    private sealed record DiscoveredEventConsumer(
        Type ServiceType,
        Type ImplementationType,
        Type EventType,
        MethodInfo InvokeMethod,
        bool UsesMassTransitConsumeContext,
        bool IsInProcessNotificationHandler = false);

    private sealed record PendingPoisonCrash(
        string ProbeName,
        ConsumerRunResult Run,
        Exception Exception);

    private sealed record ConsumerRunResult(
        List<ObservedSqlCommand> SqlCommands,
        Exception? UnhandledException,
        Exception? DiResolutionException,
        bool TriggeredDownstreamHttpInSandbox,
        bool TimedOut,
        bool ReachedHandler,
        bool PayloadSynthesized,
        BootstrappedTenantScope? BootstrappedTenant,
        string? InboundMessageMechanism = null,
        object? SynthesizedPayload = null,
        IReadOnlyDictionary<string, string>? CapturedHeaders = null);

    /// <summary>
    /// Tracks tenant context bootstrapped into a scoped <see cref="IServiceProvider"/> and restores/disposes it on exit.
    /// </summary>
    internal sealed class BootstrappedTenantScope(
        bool IsBootstrapped,
        string? TenantId,
        string? TenantIdentifier,
        string? CrossTenantId,
        string? CrossTenantIdentifier,
        string? Mechanism,
        IReadOnlyList<IDisposable> Disposables,
        Action? CleanupAction) : IDisposable
    {
        public static BootstrappedTenantScope Empty { get; } = new(false, null, null, null, null, null, [], null);

        public bool IsBootstrapped { get; } = IsBootstrapped;

        public string? TenantId { get; } = TenantId;

        public string? TenantIdentifier { get; } = TenantIdentifier;

        public string? CrossTenantId { get; } = CrossTenantId;

        public string? CrossTenantIdentifier { get; } = CrossTenantIdentifier;

        public string? Mechanism { get; } = Mechanism;

        public void Dispose()
        {
            for (int i = Disposables.Count - 1; i >= 0; i--)
            {
                try
                {
                    Disposables[i].Dispose();
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[EventConsumerSecuritySimulationModule] Disposing tenant bootstrap scope handle failed: {Message}",
                        ex.Message);
                }
            }

            CleanupAction?.Invoke();
        }
    }

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing generic multi-tenant or work-context interfaces
    /// (such as <c>IMultiTenantContext</c>, <c>IWorkContext</c>, or <c>ITenantWorkContext</c>) without
    /// referencing third-party multi-tenancy packages.
    /// </summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
    public class FakeTenantObjectProxy : DispatchProxy
    {
        private object? _tenantInfo;
        private string? _tenantId;
        private string? _tenantIdentifier;

        internal static object Create(Type targetInterface, object? tenantInfo, string? tenantId, string? tenantIdentifier)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(targetInterface, typeof(FakeTenantObjectProxy));
            object proxy = createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{targetInterface.FullName}'.");

            FakeTenantObjectProxy typed = (FakeTenantObjectProxy)proxy;
            typed._tenantInfo = tenantInfo;
            typed._tenantId = tenantId;
            typed._tenantIdentifier = tenantIdentifier;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            Type returnType = targetMethod.ReturnType;

            if (string.Equals(name, "get_TenantInfo", StringComparison.Ordinal)
                || string.Equals(name, "get_Tenant", StringComparison.Ordinal))
            {
                if (_tenantInfo is not null && returnType.IsAssignableFrom(_tenantInfo.GetType()))
                {
                    return _tenantInfo;
                }

                if (returnType.IsInterface)
                {
                    return Create(returnType, _tenantInfo, _tenantId, _tenantIdentifier);
                }
            }

            if (string.Equals(name, "get_User", StringComparison.Ordinal) && returnType.IsInterface)
            {
                return Create(returnType, _tenantInfo, _tenantId, _tenantIdentifier);
            }

            if (returnType == typeof(string))
            {
                if (string.Equals(name, "get_SiteCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Identifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Code", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_TerminalCode", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Name", StringComparison.OrdinalIgnoreCase))
                {
                    return _tenantIdentifier ?? _tenantId ?? "tenant-a";
                }

                if (string.Equals(name, "get_TenantId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_Id", StringComparison.OrdinalIgnoreCase))
                {
                    return _tenantId ?? _tenantIdentifier ?? "tenant-a";
                }

                if (string.Equals(name, "get_UserIdentifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "get_UserId", StringComparison.OrdinalIgnoreCase))
                {
                    return "11111111-1111-4111-8111-111111111111";
                }

                if (string.Equals(name, "get_UserName", StringComparison.OrdinalIgnoreCase))
                {
                    return "security-probe-user";
                }
            }

            if (returnType == typeof(bool)
                && (name.Contains("Resolved", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("HasTenant", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Authenticated", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (returnType.IsValueType)
            {
                return Activator.CreateInstance(returnType);
            }

            return null;
        }
    }

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing generic ambient inbound-message / inbox context interfaces
    /// without referencing third-party event bus packages.
    /// </summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
    public class FakeInboundMessageProxy : DispatchProxy
    {
        private Guid _messageId;
        private string _group = "security-audit";
        private string? _tenantId;
        private string? _tenantIdentifier;

        internal static object Create(
            Type targetInterface,
            Guid messageId,
            string group,
            string? tenantId,
            string? tenantIdentifier)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(targetInterface, typeof(FakeInboundMessageProxy));
            object proxy = createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{targetInterface.FullName}'.");

            FakeInboundMessageProxy typed = (FakeInboundMessageProxy)proxy;
            typed._messageId = messageId;
            typed._group = group;
            typed._tenantId = tenantId;
            typed._tenantIdentifier = tenantIdentifier;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            string memberName = name.StartsWith("get_", StringComparison.Ordinal) ? name[4..] : name;
            object? value = SynthesizeInboundMessageValue(
                memberName,
                targetMethod.ReturnType,
                _messageId,
                _group,
                _tenantId,
                _tenantIdentifier);
            if (value is not null && targetMethod.ReturnType.IsAssignableFrom(value.GetType()))
            {
                return value;
            }

            if (targetMethod.ReturnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing MassTransit <c>ConsumeContext&lt;TMessage&gt;</c>
    /// without referencing MassTransit packages.
    /// </summary>
    public class FakeConsumeContextProxy : DispatchProxy
    {
        private object? _message;
        private Guid _messageId;
        private CancellationToken _cancellationToken;

        internal static object Create(Type consumeContextInterface, object message, Guid messageId, CancellationToken ct)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(consumeContextInterface, typeof(FakeConsumeContextProxy));
            object proxy = createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{consumeContextInterface.FullName}'.");

            FakeConsumeContextProxy typed = (FakeConsumeContextProxy)proxy;
            typed._message = message;
            typed._messageId = messageId;
            typed._cancellationToken = ct;
            return proxy;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            string name = targetMethod.Name;
            if (string.Equals(name, "get_Message", StringComparison.Ordinal))
            {
                return _message;
            }

            if (string.Equals(name, "get_MessageId", StringComparison.Ordinal)
                || string.Equals(name, "get_CorrelationId", StringComparison.Ordinal))
            {
                return (Guid?)_messageId;
            }

            if (string.Equals(name, "get_CancellationToken", StringComparison.Ordinal))
            {
                return _cancellationToken;
            }

            if (string.Equals(name, "get_SentTime", StringComparison.Ordinal))
            {
                return (DateTime?)DateTime.UtcNow;
            }

            if (targetMethod.ReturnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (targetMethod.ReturnType.IsValueType)
            {
                return Activator.CreateInstance(targetMethod.ReturnType);
            }

            return null;
        }
    }
}
