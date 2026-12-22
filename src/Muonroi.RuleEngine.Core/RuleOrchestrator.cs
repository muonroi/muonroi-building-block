namespace Muonroi.RuleEngine.Core;

/// <summary>
/// Executes rules in dependency order and triggers hook handlers.
/// </summary>
/// <typeparam name="TContext">The execution context type.</typeparam>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0002", Justification = "Rule engine uses generic TContext and reflection-based dispatch where MGuard.NotNull is incompatible; null verified by prior guard checks.")]
public sealed class RuleOrchestrator<TContext>(
    IEnumerable<IRule<TContext>> rules,
    IEnumerable<IHookHandler<TContext>> hooks,
    IMLog<RuleOrchestrator<TContext>>? logger = null,
    IMJsonSerializeService? jsonSerializeService = null,
    IEnumerable<IRuleEventListener<TContext>>? listeners = null,
    ITenantQuotaTracker? quotaTracker = null,
    IRuleExecutionTracer? tracer = null,
    ISystemExecutionContextAccessor? contextAccessor = null,
    IMTraceContext? traceContext = null,
    ILicenseGuard? licenseGuard = null,
    IOptions<MRuleEngineOptions>? engineOptions = null,
    IRuleIdempotencyStore? idempotencyStore = null) : IDecisionExecutor<TContext>
{
    /// <inheritdoc/>
    public string Source => "Muonroi.RuleEngine.Core.RuleOrchestrator";


    /// <summary>
    /// Initializes a new instance of the <see cref="RuleOrchestrator{TContext}"/> class.
    /// </summary>
    /// <param name="rules">The rules to orchestrate.</param>
    /// <param name="hooks">The hook handlers.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="listeners">The rule event listeners.</param>
    /// <param name="quotaTracker">The tenant quota tracker.</param>
    /// <param name="tracer">The rule execution tracer.</param>
    /// <param name="contextAccessor">The system execution context accessor.</param>
    /// <param name="traceContext">The trace context.</param>
    public RuleOrchestrator(
        IEnumerable<IRule<TContext>> rules,
        IEnumerable<IHookHandler<TContext>> hooks,
        IMLog<RuleOrchestrator<TContext>>? logger,
        IEnumerable<IRuleEventListener<TContext>>? listeners,
        ITenantQuotaTracker? quotaTracker = null,
        IRuleExecutionTracer? tracer = null,
        ISystemExecutionContextAccessor? contextAccessor = null,
        IMTraceContext? traceContext = null)
        : this(rules, hooks, logger, null, listeners, quotaTracker, tracer, contextAccessor, traceContext)
    {
    }

    private readonly IReadOnlyList<IRule<TContext>> _rules = [.. Order(rules)];
    private readonly ILicenseGuard? _licenseGuard = licenseGuard;
    private readonly RuleExecutionLimits _configuredLimits =
        engineOptions?.Value.ExecutionLimits ?? RuleExecutionLimits.Default;

    // DI registers a singleton store so keys dedupe across requests; a
    // manually constructed orchestrator dedupes within its own lifetime.
    private readonly IRuleIdempotencyStore _idempotencyStore =
        idempotencyStore ?? new InMemoryRuleIdempotencyStore();

    private readonly IEnumerable<IRuleEventListener<TContext>> _listeners = listeners ?? [];
    private readonly IMJsonSerializeService _jsonSerializeService =
        jsonSerializeService ?? new MJsonSerializeService();
    private readonly ITenantQuotaTracker? _quotaTracker = quotaTracker;
    private readonly IRuleExecutionTracer? _tracer = tracer;
    private readonly ISystemExecutionContextAccessor? _contextAccessor = contextAccessor;
    private readonly IMTraceContext? _traceContext = traceContext;

    /// <summary>
    /// Executes the orchestration pipeline.
    /// </summary>
    /// <param name="context">The execution context.</param>
    /// <param name="filterPoint">Optional hook point filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="Task{FactBag}"/> representing the asynchronous operation.</returns>
    public Task<FactBag> ExecuteAsync(TContext context, HookPoint? filterPoint = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, new RuleExecutionRequest { FilterPoint = filterPoint }, cancellationToken);

    /// <summary>
    /// Executes the orchestration pipeline with per-call controls: an
    /// optional idempotency key (duplicate submissions replay the first
    /// result instead of re-running rules) and optional resource-limit
    /// overrides (timeout / max steps / max facts).
    /// </summary>
    /// <param name="context">The execution context.</param>
    /// <param name="request">Idempotency key, limit overrides and hook-point filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The fact bag produced by the execution (a private copy when replayed).</returns>
    /// <exception cref="RuleExecutionLimitExceededException">A resource limit was exceeded.</exception>
    public async Task<FactBag> ExecuteAsync(
        TContext context, RuleExecutionRequest request, CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(request);
        _licenseGuard?.EnsureFeature(FreeTierFeatures.Premium.RuleEngine);
        RuleExecutionLimits limits = ResolveLimits(request);

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return await RunGuardedAsync(
                limits,
                guard => ExecuteCoreAsync(context, request.FilterPoint, guard, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        string scopedKey = ScopeKey("exec", context, request.FilterPoint, request.IdempotencyKey);
        RuleIdempotencyOutcome<FactBag> outcome = await _idempotencyStore.ExecuteOnceAsync(
            scopedKey,
            token => RunGuardedAsync(
                limits,
                guard => ExecuteCoreAsync(context, request.FilterPoint, guard, token),
                token),
            clone: facts => facts.Clone(),
            cancellationToken).ConfigureAwait(false);
        return outcome.Result;
    }

    private async Task<FactBag> ExecuteCoreAsync(
        TContext context, HookPoint? filterPoint, RuleExecutionGuard guard, CancellationToken cancellationToken)
    {
        cancellationToken = guard.Token;
        FactBag facts = new();
        bool hasFilter = filterPoint.HasValue;
        string? tenantId = ResolveTenantId(context);
        bool concurrentReserved = false;
        int executedRuleCount = 0;

        if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId))
        {
            bool allowedConcurrent = await _quotaTracker.CheckQuotaAsync(
                tenantId,
                QuotaType.ConcurrentExecutions,
                1,
                cancellationToken);
            if (!allowedConcurrent)
            {
                throw new QuotaExceededException($"Concurrent execution quota exceeded for tenant '{tenantId}'.");
            }

            await _quotaTracker.IncrementUsageAsync(tenantId, QuotaType.ConcurrentExecutions, 1, cancellationToken);
            concurrentReserved = true;
        }

        try
        {
            foreach (IRule<TContext> rule in _rules)
            {
                if (hasFilter && rule.HookPoint != filterPoint!.Value)
                {
                    continue;
                }

                guard.Step();
                guard.CheckFacts(facts.Count);

                if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId))
                {
                    bool canEvaluate = await _quotaTracker.CheckQuotaAsync(
                        tenantId,
                        QuotaType.RuleEvaluationsPerSecond,
                        1,
                        cancellationToken);
                    if (!canEvaluate)
                    {
                        throw new QuotaExceededException($"Rule evaluation quota exceeded for tenant '{tenantId}'.");
                    }

                    await _quotaTracker.IncrementUsageAsync(
                        tenantId,
                        QuotaType.RuleEvaluationsPerSecond,
                        1,
                        cancellationToken);
                }

                logger?.Info("Executing rule {Rule} with facts {@Facts}", rule.Name, facts);

                string version = rule.GetType().Assembly.GetName().Version?.ToString() ?? "unknown";
                string? traceTenantId = Activity.Current?.GetTagItem("tenant.id") as string;
                TagList tags = new() { { "rule.id", rule.Code }, { "rule.set.version", version } };
                if (!string.IsNullOrEmpty(traceTenantId))
                {
                    tags.Add("tenant.id", traceTenantId);
                }

                RuleEngineTelemetry.RulesMatched.Add(1, tags);

                await NotifyMatched(rule, context, facts, cancellationToken);

                // ── Diagnostics ──────────────────────────────────────────────────
                using var ruleNode = _traceContext?.Current?.BeginNode(rule.Code, MTraceNodeType.Rule);

                Dictionary<string, object?> beforeFacts = new(facts.AsReadOnly());
                await TraceRuleAsync(
                    rule,
                    context,
                    facts,
                    beforeFacts,
                    RuleTracePhase.BeforeEval,
                    elapsed: TimeSpan.Zero,
                    isSuccess: true,
                    failureReason: null,
                    exception: null,
                    cancellationToken);

                using Activity? activity = RuleEngineTelemetry.ActivitySource.StartActivity(rule.Name, ActivityKind.Internal);
                activity?.SetTag("rule.id", rule.Code);
                activity?.SetTag("rule.set.version", version);
                if (!string.IsNullOrEmpty(traceTenantId))
                {
                    activity?.SetTag("tenant.id", traceTenantId);
                }

                Stopwatch sw = Stopwatch.StartNew();
                RuleResult result = RuleResult.Passed();
                try
                {
                    await RunHooks(HookPoint.BeforeRule, rule, RuleResult.Passed(), facts, context, null,
                        cancellationToken);

                    result = await rule.EvaluateAsync(context, facts, cancellationToken);
                    await TraceRuleAsync(
                        rule,
                        context,
                        facts,
                        beforeFacts,
                        RuleTracePhase.AfterEval,
                        elapsed: sw.Elapsed,
                        isSuccess: result.IsSuccess,
                        failureReason: result.IsSuccess ? null : BuildRuleFailureMessage(rule, result),
                        exception: null,
                        cancellationToken);

                    if (result.IsSuccess)
                    {
                        await rule.ExecuteAsync(context, cancellationToken);
                        await TraceRuleAsync(
                            rule,
                            context,
                            facts,
                            beforeFacts,
                            RuleTracePhase.AfterExec,
                            elapsed: sw.Elapsed,
                            isSuccess: true,
                            failureReason: null,
                            exception: null,
                            cancellationToken);
                    }

                    sw.Stop();
                    await RunHooks(HookPoint.AfterRule, rule, result, facts, context, sw.Elapsed, cancellationToken);

                    if (!result.IsSuccess)
                    {
                        string errorMessage = result.Errors.Count > 0
                            ? string.Join("; ", result.Errors)
                            : $"Rule {rule.Name} failed.";
                        logger?.Warn("Rule {Rule} failed: {Error}", rule.Name, errorMessage);
                        MGuard.State(false, errorMessage);
                    }

                    executedRuleCount++;
                    logger?.Info("Rule {Rule} succeeded in {Elapsed} ms with facts {@Facts}", rule.Name,
                         sw.ElapsedMilliseconds, facts);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    result = RuleResult.Failure(ex.Message);
                    await RunHooks(HookPoint.Error, rule, result, facts, context, sw.Elapsed, cancellationToken);
                    await TraceRuleAsync(
                        rule,
                        context,
                        facts,
                        beforeFacts,
                        RuleTracePhase.Error,
                        elapsed: sw.Elapsed,
                        isSuccess: false,
                        failureReason: ex.Message,
                        exception: ex,
                        cancellationToken);
                    logger?.Error(ex, "Rule {Rule} failed after {Elapsed} ms", rule.Name, sw.ElapsedMilliseconds);
                    throw;
                }
                finally
                {
                    IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes =
                        DetectChanges(beforeFacts, facts.AsReadOnly());
                    activity?.SetTag("rule.success", result.IsSuccess);
                    activity?.SetTag("rule.duration_ms", sw.Elapsed.TotalMilliseconds);
                    foreach (KeyValuePair<string, (object? OldValue, object? NewValue)> change in changes)
                    {
                        activity?.SetTag($"fact.{change.Key}.old", change.Value.OldValue);
                        activity?.SetTag($"fact.{change.Key}.new", change.Value.NewValue);
                    }

                    RuleEngineTelemetry.RuleEvalDuration.Record(sw.Elapsed.TotalMilliseconds, tags);
                    RuleEngineTelemetry.RulesFired.Add(1, tags);
                    await NotifyFired(rule, result, facts, changes, context, sw.Elapsed, cancellationToken);
                }

                guard.CheckFacts(facts.Count);
                guard.CheckTimeout();
            }

            if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId) && executedRuleCount > 0)
            {
                await _quotaTracker.IncrementUsageAsync(
                    tenantId,
                    QuotaType.RuleExecutionsPerDay,
                    executedRuleCount,
                    cancellationToken);
            }

            return facts;
        }
        finally
        {
            if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId) && concurrentReserved)
            {
                await _quotaTracker.IncrementUsageAsync(
                    tenantId,
                    QuotaType.ConcurrentExecutions,
                    -1,
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Executes rules and returns a structured orchestration result using the requested <paramref name="executionMode"/>.
    /// </summary>
    /// <param name="context">Execution context.</param>
    /// <param name="executionMode">Failure-handling strategy for orchestration.</param>
    /// <param name="filterPoint">Optional hook point filter.</param>
    /// <param name="initialFacts">Optional facts</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed execution outcome with per-rule results, errors, and compensation errors.</returns>
    public Task<OrchestratorResult> ExecuteWithResultAsync(
        TContext context,
        ExecutionMode executionMode = ExecutionMode.AllOrNothing,
        HookPoint? filterPoint = null,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
        => ExecuteWithResultAsync(
            context, executionMode,
            new RuleExecutionRequest { FilterPoint = filterPoint },
            initialFacts, cancellationToken);

    /// <summary>
    /// Executes rules and returns a structured result, with per-call
    /// idempotency and resource-limit controls. A completed run — including
    /// one whose result reports rule failures — is stored under the
    /// idempotency key and replayed for duplicates; a run that throws
    /// (including a limit breach) is not stored and may be retried.
    /// </summary>
    /// <param name="context">Execution context.</param>
    /// <param name="executionMode">Failure-handling strategy for orchestration.</param>
    /// <param name="request">Idempotency key, limit overrides and hook-point filter.</param>
    /// <param name="initialFacts">Optional facts seeded before execution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed execution outcome with per-rule results, errors, and compensation errors.</returns>
    /// <exception cref="RuleExecutionLimitExceededException">A resource limit was exceeded.</exception>
    public async Task<OrchestratorResult> ExecuteWithResultAsync(
        TContext context,
        ExecutionMode executionMode,
        RuleExecutionRequest request,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithResultGuardedAsync(
            context, executionMode, request, initialFacts, traceCollector: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Executes rules like <see cref="ExecuteWithResultAsync(TContext, ExecutionMode, HookPoint?, IReadOnlyDictionary{string, object?}?, CancellationToken)"/> and additionally
    /// populates <see cref="OrchestratorResult.Trace"/> with the decision explanation
    /// tree: every rule as applied / not-applied / skipped / failed / error, with
    /// reason, timing, before/after fact changes, and nested-execution children
    /// (e.g. a decision table invoked from a rule). Plain execution paths collect
    /// no trace and are unchanged.
    /// </summary>
    /// <param name="context">Execution context.</param>
    /// <param name="executionMode">Failure-handling strategy for orchestration.</param>
    /// <param name="filterPoint">Optional hook point filter.</param>
    /// <param name="initialFacts">Optional facts seeded before execution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detailed execution outcome with the explanation trace populated.</returns>
    public async Task<OrchestratorResult> ExecuteWithTraceAsync(
        TContext context,
        ExecutionMode executionMode,
        HookPoint? filterPoint = null,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        DecisionTraceCollector collector = new(Source, typeof(TContext).Name);
        OrchestratorResult result = await ExecuteWithResultGuardedAsync(
            context, executionMode, new RuleExecutionRequest { FilterPoint = filterPoint },
            initialFacts, collector, cancellationToken);
        return result with { Trace = collector.Complete(result) };
    }

    /// <inheritdoc/>
    public async Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        TContext context,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        OrchestratorResult result = await ExecuteWithTraceAsync(
            context, ExecutionMode.AllOrNothing, null, initialFacts, cancellationToken);
        return new DecisionExecutionResult(
            result.IsSuccess,
            result.Facts,
            result.Trace!,
            result.Errors,
            result.RuleResults,
            result.CompensationErrors);
    }

    // Single guarded entry point shared by the plain, idempotent and traced
    // paths: limits/idempotency from the request always apply, and when a
    // trace collector is supplied the same run also builds the explanation
    // tree. The traced path passes no idempotency key, so a stored replay
    // never has to reconstruct a trace.
    private async Task<OrchestratorResult> ExecuteWithResultGuardedAsync(
        TContext context,
        ExecutionMode executionMode,
        RuleExecutionRequest request,
        IReadOnlyDictionary<string, object?>? initialFacts,
        DecisionTraceCollector? traceCollector,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(request);
        _licenseGuard?.EnsureFeature(FreeTierFeatures.Premium.RuleEngine);
        RuleExecutionLimits limits = ResolveLimits(request);

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return await RunGuardedAsync(
                limits,
                guard => ExecuteWithResultCoreAsync(
                    context, executionMode, request.FilterPoint, initialFacts, guard, traceCollector,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        string scopedKey = ScopeKey(
            $"exec-result:{executionMode}", context, request.FilterPoint, request.IdempotencyKey);
        RuleIdempotencyOutcome<OrchestratorResult> outcome = await _idempotencyStore.ExecuteOnceAsync(
            scopedKey,
            token => RunGuardedAsync(
                limits,
                guard => ExecuteWithResultCoreAsync(
                    context, executionMode, request.FilterPoint, initialFacts, guard, traceCollector, token),
                token),
            clone: CloneResult,
            cancellationToken).ConfigureAwait(false);
        return outcome.Result;
    }

    private async Task<OrchestratorResult> ExecuteWithResultCoreAsync(
        TContext context,
        ExecutionMode executionMode,
        HookPoint? filterPoint,
        IReadOnlyDictionary<string, object?>? initialFacts,
        RuleExecutionGuard guard,
        DecisionTraceCollector? traceCollector,
        CancellationToken cancellationToken)
    {
        cancellationToken = guard.Token;
        FactBag facts = new();
        if (initialFacts is not null)
        {
            foreach ((string key, object? value) in initialFacts)
            {
                facts.Set(key, value!);
            }
        }
        guard.CheckFacts(facts.Count);
        traceCollector?.Begin(facts.Snapshot());
        Dictionary<string, RuleResult> ruleResults = [];
        List<string> errors = [];
        List<string> compensationErrors = [];
        List<ICompensatableRule<TContext>> executedCompensatableRules = [];

        bool hasFilter = filterPoint.HasValue;
        string? tenantId = ResolveTenantId(context);
        bool concurrentReserved = false;
        int executedRuleCount = 0;

        if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId))
        {
            bool allowedConcurrent = await _quotaTracker.CheckQuotaAsync(
                tenantId,
                QuotaType.ConcurrentExecutions,
                1,
                cancellationToken);
            if (!allowedConcurrent)
            {
                string message = $"Concurrent execution quota exceeded for tenant '{tenantId}'.";
                errors.Add(message);
                if (traceCollector is not null)
                {
                    traceCollector.RootReason = message;
                    RuleTraceNodeFactory.AddSkipped(traceCollector, _rules, 0, filterPoint, "Execution rejected before any rule ran.");
                }

                return OrchestratorResult.Failure(executionMode, facts, ruleResults, errors, compensationErrors);
            }

            await _quotaTracker.IncrementUsageAsync(tenantId, QuotaType.ConcurrentExecutions, 1, cancellationToken);
            concurrentReserved = true;
        }

        try
        {
            for (int ruleIndex = 0; ruleIndex < _rules.Count; ruleIndex++)
            {
                IRule<TContext> rule = _rules[ruleIndex];
                if (hasFilter && rule.HookPoint != filterPoint!.Value)
                {
                    traceCollector?.Add(RuleTraceNodeFactory.Build(
                        rule, TraceOutcome.Skipped,
                        $"Filtered out: rule hook point is {rule.HookPoint}, filter is {filterPoint!.Value}.",
                        DateTimeOffset.UtcNow, TimeSpan.Zero, [], []));
                    continue;
                }

                guard.Step();
                guard.CheckFacts(facts.Count);

                if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId))
                {
                    bool canEvaluate = await _quotaTracker.CheckQuotaAsync(
                        tenantId,
                        QuotaType.RuleEvaluationsPerSecond,
                        1,
                        cancellationToken);
                    if (!canEvaluate)
                    {
                        string message = $"Rule evaluation quota exceeded for tenant '{tenantId}'.";
                        RuleResult quotaFailure = RuleResult.Failure(message);
                        ruleResults[rule.Code] = quotaFailure;
                        errors.Add(message);
                        traceCollector?.Add(RuleTraceNodeFactory.Build(
                            rule, TraceOutcome.Failed, message,
                            DateTimeOffset.UtcNow, TimeSpan.Zero, [], []));
                        if (executionMode == ExecutionMode.CompensateOnFailure)
                        {
                            await CompensateAsync(executedCompensatableRules, context, facts, compensationErrors,
                                traceCollector, cancellationToken);
                        }

                        if (executionMode != ExecutionMode.BestEffort)
                        {
                            if (traceCollector is not null)
                            {
                                RuleTraceNodeFactory.AddSkipped(traceCollector, _rules, ruleIndex + 1, filterPoint,
                                    "Execution stopped after a rule failure.");
                            }

                            break;
                        }

                        continue;
                    }

                    await _quotaTracker.IncrementUsageAsync(
                        tenantId,
                        QuotaType.RuleEvaluationsPerSecond,
                        1,
                        cancellationToken);
                }

                logger?.Info("Executing rule {Rule} with facts {@Facts}", rule.Name, facts);

                string version = rule.GetType().Assembly.GetName().Version?.ToString() ?? "unknown";
                string? traceTenantId = Activity.Current?.GetTagItem("tenant.id") as string;
                TagList tags = new() { { "rule.id", rule.Code }, { "rule.set.version", version } };
                if (!string.IsNullOrEmpty(traceTenantId))
                {
                    tags.Add("tenant.id", traceTenantId);
                }

                RuleEngineTelemetry.RulesMatched.Add(1, tags);
                await NotifyMatched(rule, context, facts, cancellationToken);

                // ── Diagnostics ──────────────────────────────────────────────────
                using var ruleNode = _traceContext?.Current?.BeginNode(rule.Code, MTraceNodeType.Rule);

                Dictionary<string, object?> beforeFacts = new(facts.AsReadOnly());
                await TraceRuleAsync(
                    rule,
                    context,
                    facts,
                    beforeFacts,
                    RuleTracePhase.BeforeEval,
                    elapsed: TimeSpan.Zero,
                    isSuccess: true,
                    failureReason: null,
                    exception: null,
                    cancellationToken);
                using Activity? activity = RuleEngineTelemetry.ActivitySource.StartActivity(rule.Name, ActivityKind.Internal);
                activity?.SetTag("rule.id", rule.Code);
                activity?.SetTag("rule.set.version", version);
                if (!string.IsNullOrEmpty(traceTenantId))
                {
                    activity?.SetTag("tenant.id", traceTenantId);
                }

                Stopwatch sw = Stopwatch.StartNew();
                RuleResult result = RuleResult.Passed();
                bool stopExecution = false;
                DateTimeOffset ruleStartedAt = DateTimeOffset.UtcNow;
                string? ruleExceptionMessage = null;
                DecisionTraceCollector.ChildSink? childSink = traceCollector?.CreateChildSink();
                using IDisposable? traceScope = childSink is null ? null : DecisionTraceScope.Push(childSink);

                try
                {
                    await RunHooks(HookPoint.BeforeRule, rule, RuleResult.Passed(), facts, context, null,
                        cancellationToken);

                    result = await rule.EvaluateAsync(context, facts, cancellationToken);
                    await TraceRuleAsync(
                        rule,
                        context,
                        facts,
                        beforeFacts,
                        RuleTracePhase.AfterEval,
                        elapsed: sw.Elapsed,
                        isSuccess: result.IsSuccess,
                        failureReason: result.IsSuccess ? null : BuildRuleFailureMessage(rule, result),
                        exception: null,
                        cancellationToken);

                    if (result.IsSuccess)
                    {
                        await rule.ExecuteAsync(context, cancellationToken);
                        await TraceRuleAsync(
                            rule,
                            context,
                            facts,
                            beforeFacts,
                            RuleTracePhase.AfterExec,
                            elapsed: sw.Elapsed,
                            isSuccess: true,
                            failureReason: null,
                            exception: null,
                            cancellationToken);
                        executedRuleCount++;
                        if (executionMode == ExecutionMode.CompensateOnFailure && rule is ICompensatableRule<TContext> compensatableRule)
                        {
                            executedCompensatableRules.Add(compensatableRule);
                        }
                    }

                    sw.Stop();
                    await RunHooks(HookPoint.AfterRule, rule, result, facts, context, sw.Elapsed, cancellationToken);

                    if (!result.IsSuccess)
                    {
                        await RunHooks(HookPoint.Error, rule, result, facts, context, sw.Elapsed, cancellationToken);
                        string errorMessage = BuildRuleFailureMessage(rule, result);
                        await TraceRuleAsync(
                            rule,
                            context,
                            facts,
                            beforeFacts,
                            RuleTracePhase.Error,
                            elapsed: sw.Elapsed,
                            isSuccess: false,
                            failureReason: errorMessage,
                            exception: null,
                            cancellationToken);
                        errors.Add(errorMessage);
                        logger?.Warn("Rule {Rule} failed: {Error}", rule.Name, errorMessage);
                        stopExecution = executionMode != ExecutionMode.BestEffort;
                    }
                    else
                    {
                        logger?.Info("Rule {Rule} succeeded in {Elapsed} ms with facts {@Facts}", rule.Name,
                             sw.ElapsedMilliseconds, facts);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (RuleExecutionLimitExceededException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    ruleExceptionMessage = ex.Message;
                    result = RuleResult.Failure(ex.Message);
                    await RunHooks(HookPoint.Error, rule, result, facts, context, sw.Elapsed, cancellationToken);
                    logger?.Error(ex, "Rule {Rule} failed after {Elapsed} ms", rule.Name, sw.ElapsedMilliseconds);
                    await TraceRuleAsync(
                        rule,
                        context,
                        facts,
                        beforeFacts,
                        RuleTracePhase.Error,
                        elapsed: sw.Elapsed,
                        isSuccess: false,
                        failureReason: ex.Message,
                        exception: ex,
                        cancellationToken);
                    errors.Add(ex.Message);
                    stopExecution = executionMode != ExecutionMode.BestEffort;
                }
                finally
                {
                    IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes =
                        DetectChanges(beforeFacts, facts.AsReadOnly());
                    activity?.SetTag("rule.success", result.IsSuccess);
                    activity?.SetTag("rule.duration_ms", sw.Elapsed.TotalMilliseconds);
                    foreach (KeyValuePair<string, (object? OldValue, object? NewValue)> change in changes)
                    {
                        activity?.SetTag($"fact.{change.Key}.old", change.Value.OldValue);
                        activity?.SetTag($"fact.{change.Key}.new", change.Value.NewValue);
                    }

                    ruleResults[rule.Code] = result;
                    if (traceCollector is not null && childSink is not null)
                    {
                        TraceOutcome outcome = ruleExceptionMessage is not null
                            ? TraceOutcome.Error
                            : result.Outcome ??
                              (result.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed);
                        string? reason = ruleExceptionMessage ?? result.Reason ??
                            (result.IsSuccess ? null : BuildRuleFailureMessage(rule, result));
                        traceCollector.Add(RuleTraceNodeFactory.Build(
                            rule, outcome, reason, ruleStartedAt, sw.Elapsed,
                            DecisionTraceDiff.Compute(beforeFacts, facts.AsReadOnly()),
                            childSink.Children));
                    }

                    RuleEngineTelemetry.RuleEvalDuration.Record(sw.Elapsed.TotalMilliseconds, tags);
                    RuleEngineTelemetry.RulesFired.Add(1, tags);
                    await NotifyFired(rule, result, facts, changes, context, sw.Elapsed, cancellationToken);
                }

                guard.CheckFacts(facts.Count);
                guard.CheckTimeout();

                if (stopExecution)
                {
                    if (executionMode == ExecutionMode.CompensateOnFailure)
                    {
                        await CompensateAsync(executedCompensatableRules, context, facts, compensationErrors,
                            traceCollector, cancellationToken);
                    }

                    if (traceCollector is not null)
                    {
                        RuleTraceNodeFactory.AddSkipped(traceCollector, _rules, ruleIndex + 1, filterPoint,
                            "Execution stopped after a rule failure.");
                    }

                    break;
                }
            }

            if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId) && executedRuleCount > 0)
            {
                await _quotaTracker.IncrementUsageAsync(
                    tenantId,
                    QuotaType.RuleExecutionsPerDay,
                    executedRuleCount,
                    cancellationToken);
            }

            if (errors.Count == 0)
            {
                return OrchestratorResult.Success(executionMode, facts, ruleResults);
            }

            return OrchestratorResult.Failure(executionMode, facts, ruleResults, errors, compensationErrors);
        }
        finally
        {
            if (_quotaTracker is not null && !string.IsNullOrWhiteSpace(tenantId) && concurrentReserved)
            {
                await _quotaTracker.IncrementUsageAsync(
                    tenantId,
                    QuotaType.ConcurrentExecutions,
                    -1,
                    cancellationToken);
            }
        }
    }

    private RuleExecutionLimits ResolveLimits(RuleExecutionRequest request)
    {
        RuleExecutionLimits limits = request.Limits ?? _configuredLimits;
        limits.Validate();
        return limits;
    }

    private string ScopeKey(string operation, TContext context, HookPoint? filterPoint, string key)
        => $"{operation}|{typeof(TContext).FullName}|{ResolveTenantId(context) ?? "-"}|{filterPoint}|{key}";

    private static OrchestratorResult CloneResult(OrchestratorResult result) => result with
    {
        Facts = result.Facts.Clone(),
        RuleResults = new Dictionary<string, RuleResult>(result.RuleResults),
        Errors = [.. result.Errors],
        CompensationErrors = [.. result.CompensationErrors]
    };

    private static async Task<T> RunGuardedAsync<T>(
        RuleExecutionLimits limits,
        Func<RuleExecutionGuard, Task<T>> run,
        CancellationToken cancellationToken)
    {
        using RuleExecutionGuard guard = new(limits, cancellationToken);
        try
        {
            return await run(guard).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw guard.TranslateCancellation(ex, cancellationToken);
        }
    }

    private async Task CompensateAsync(
        IReadOnlyList<ICompensatableRule<TContext>> executedCompensatableRules,
        TContext context,
        FactBag facts,
        List<string> compensationErrors,
        DecisionTraceCollector? traceCollector,
        CancellationToken cancellationToken)
    {
        for (int idx = executedCompensatableRules.Count - 1; idx >= 0; idx--)
        {
            ICompensatableRule<TContext> rule = executedCompensatableRules[idx];
            DateTimeOffset compensateStartedAt = DateTimeOffset.UtcNow;
            IReadOnlyDictionary<string, object?> beforeCompensate = facts.Snapshot();
            Stopwatch compensateSw = Stopwatch.StartNew();
            try
            {
                await rule.CompensateAsync(context, facts, cancellationToken);
                compensateSw.Stop();
                if (traceCollector is not null)
                {
                    TraceNodeBuilder node = new()
                    {
                        Code = rule.Code,
                        Name = rule.Name,
                        Kind = TraceNodeKind.Rule,
                        Outcome = TraceOutcome.Applied,
                        Reason = "Compensation executed.",
                        StartedAt = compensateStartedAt,
                        Duration = compensateSw.Elapsed,
                        Changes = DecisionTraceDiff.Compute(beforeCompensate, facts.AsReadOnly())
                    };
                    node.SetMetadata("phase", "compensate");
                    traceCollector.Add(node.Build());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                compensateSw.Stop();
                string message = $"Compensation failed for rule {rule.Code}: {ex.Message}";
                if (traceCollector is not null)
                {
                    TraceNodeBuilder node = new()
                    {
                        Code = rule.Code,
                        Name = rule.Name,
                        Kind = TraceNodeKind.Rule,
                        Outcome = TraceOutcome.Error,
                        Reason = message,
                        StartedAt = compensateStartedAt,
                        Duration = compensateSw.Elapsed,
                        Changes = DecisionTraceDiff.Compute(beforeCompensate, facts.AsReadOnly())
                    };
                    node.SetMetadata("phase", "compensate");
                    traceCollector.Add(node.Build());
                }
                await TraceRuleAsync(
                    rule,
                    context,
                    facts,
                    new Dictionary<string, object?>(facts.AsReadOnly()),
                    RuleTracePhase.Compensate,
                    elapsed: TimeSpan.Zero,
                    isSuccess: false,
                    failureReason: message,
                    exception: ex,
                    cancellationToken);
                compensationErrors.Add(message);
                logger?.Error(ex, "Compensation failed for rule {Rule}", rule.Name);
            }
        }
    }

    private static string BuildRuleFailureMessage(IRule<TContext> rule, RuleResult result)
    {
        return result.Errors.Count > 0
            ? string.Join("; ", result.Errors)
            : $"Rule {rule.Name} failed.";
    }

    private async Task RunHooks(HookPoint point, IRule<TContext> rule, RuleResult result, FactBag facts,
        TContext context, TimeSpan? duration, CancellationToken token)
    {
        foreach (IHookHandler<TContext> hook in hooks)
        {
            try
            {
                await hook.HandleAsync(point, rule, result, facts, context, duration, token);
            }
            catch (Exception ex)
            {
                logger?.Error(ex, "Hook execution failed at {Point} for {Rule}", point, rule.Name);
            }
        }
    }

    private async Task NotifyMatched(IRule<TContext> rule, TContext context, FactBag facts, CancellationToken token)
    {
        foreach (IRuleEventListener<TContext> listener in _listeners)
        {
            try
            {
                await listener.OnRuleMatchedAsync(rule, context, facts, token);
            }
            catch (Exception ex)
            {
                logger?.Error(ex, "Event listener failed for rule {Rule} (matched)", rule.Name);
            }
        }
    }

    private async Task NotifyFired(IRule<TContext> rule, RuleResult result, FactBag facts,
        IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes, TContext context, TimeSpan duration,
        CancellationToken token)
    {
        foreach (IRuleEventListener<TContext> listener in _listeners)
        {
            try
            {
                await listener.OnRuleFiredAsync(rule, result, facts, changes, context, duration, token);
            }
            catch (Exception ex)
            {
                logger?.Error(ex, "Event listener failed for rule {Rule} (fired)", rule.Name);
            }
        }
    }

    private async ValueTask TraceRuleAsync(
        IRule<TContext> rule,
        TContext context,
        FactBag facts,
        IReadOnlyDictionary<string, object?> factsBefore,
        RuleTracePhase phase,
        TimeSpan elapsed,
        bool isSuccess,
        string? failureReason,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        if (_tracer is null)
        {
            return;
        }

        string? tenantId = ResolveTenantId(context);
        if (!_tracer.IsEnabled(tenantId))
        {
            return;
        }

        try
        {
            ISystemExecutionContext executionContext = _contextAccessor?.Get() ?? SystemExecutionContext.Empty;
            IReadOnlyDictionary<string, object?> afterFacts = facts.AsReadOnly();
            IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes =
                DetectChanges(new Dictionary<string, object?>(factsBefore), afterFacts);

            RuleTraceEntry entry = new()
            {
                TenantId = tenantId ?? string.Empty,
                CorrelationId = ResolveCorrelationId(executionContext),
                TraceSessionId = _traceContext?.Current?.SessionId,
                UserId = executionContext.UserId ?? string.Empty,
                SourceType = executionContext.SourceType,
                RuleName = rule.Name,
                RuleSetVersion = rule.GetType().Assembly.GetName().Version?.ToString() ?? "unknown",
                Phase = phase,
                ExecutedAt = DateTimeOffset.UtcNow,
                ElapsedMs = (long)elapsed.TotalMilliseconds,
                IsSuccess = isSuccess,
                FailureReason = failureReason,
                ExceptionType = exception?.GetType().FullName,
                ExceptionMessage = exception?.Message,
                InputFactsJson = SerializeFacts(factsBefore),
                OutputFactsJson = SerializeFacts(afterFacts),
                ChangedFactKeys = [.. changes.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)]
            };

            await _tracer.TraceAsync(entry, cancellationToken);
        }
        catch
        {
            // Never let tracing impact rule execution pipeline.
        }
    }

    private static string ResolveCorrelationId(ISystemExecutionContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.CorrelationId))
        {
            return context.CorrelationId;
        }

        return Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
    }

    private string? SerializeFacts(IReadOnlyDictionary<string, object?> facts)
    {
        try
        {
            return _jsonSerializeService.Serialize(facts);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, (object? OldValue, object? NewValue)> DetectChanges(
        Dictionary<string, object?> before, IReadOnlyDictionary<string, object?> after)
    {
        Dictionary<string, (object?, object?)> diff = [];
        foreach ((string key, object? value) in after)
        {
            before.TryGetValue(key, out object? oldValue);
            if (!Equals(oldValue, value))
            {
                diff[key] = (oldValue, value);
            }
        }

        foreach ((string key, object? oldValue) in before)
        {
            if (!after.ContainsKey(key))
            {
                diff[key] = (oldValue, null);
            }
        }

        return diff;
    }

    private static List<IRule<TContext>> Order(IEnumerable<IRule<TContext>> rules)
    {
        Dictionary<string, IRule<TContext>> map = rules.ToDictionary(r => r.Code);
        Dictionary<Type, string> typeMap = [];
        foreach (IRule<TContext>? rule in map.Values)
        {
            _ = typeMap.TryAdd(rule.GetType(), rule.Code);
        }

        List<IRule<TContext>> result = [];
        HashSet<string> visiting = [];
        HashSet<string> visited = [];

        foreach (string code in map.Values
                     .OrderBy(rule => rule.Order)
                     .ThenBy(rule => rule.Code, StringComparer.OrdinalIgnoreCase)
                     .Select(rule => rule.Code))
        {
            Visit(code);
        }

        return result;

        void Visit(string code)
        {
            if (visited.Contains(code))
            {
                return;
            }

            if (!visiting.Add(code))
            {
                MGuard.State(false, "Cyclic rule dependency detected.", "CIRCULAR_DEPENDENCY");
            }

            foreach (string dep in map[code].DependsOn
                         .OrderBy(dep => map[dep].Order)
                         .ThenBy(dep => dep, StringComparer.OrdinalIgnoreCase))
            {
                if (!map.ContainsKey(dep))
                {
                    MGuard.Fail<object>("RuleDependency", dep);
                }

                Visit(dep);
            }

            foreach (Type depType in map[code].Dependencies)
            {
                if (!typeMap.TryGetValue(depType, out string? depCode))
                {
                    MGuard.Fail<object>("RuleDependency", depType.Name);
                }

                Visit(depCode);
            }

            visiting.Remove(code);
            visited.Add(code);
            result.Add(map[code]);
        }
    }

    private static string? ResolveTenantId(TContext context)
    {
        if (context is null)
        {
            return Activity.Current?.GetTagItem("tenant.id") as string;
        }

        PropertyInfo? tenantIdProperty = context.GetType().GetProperty(
            "TenantId",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        if (tenantIdProperty?.GetValue(context) is string tenantId && !string.IsNullOrWhiteSpace(tenantId))
        {
            return tenantId;
        }

        return Activity.Current?.GetTagItem("tenant.id") as string;
    }
}

