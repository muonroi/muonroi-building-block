namespace Muonroi.RuleEngine.Runtime.Rules;

/// <summary>
/// A simple rule engine that allows registering different rules and executing them
/// based on their <see cref="RuleType"/>. This helps separating validation logic
/// from business logic and lets callers decide which rules to run at runtime.
/// </summary>
/// <typeparam name="T">Type of context passed to each rule.</typeparam>
public sealed class RuleEngine<T>(
    IOptionsMonitor<RuleOptions>? options = null,
    IMLog<RuleEngine<T>>? logger = null,
    IRuleActivationStrategy<T>? activation = null,
    ILicenseGuard? licenseGuard = null,
    ISystemExecutionContextAccessor? executionContextAccessor = null,
    IRuleIdempotencyStore? idempotencyStore = null) : IDecisionExecutor<T>
{
    private readonly IRuleIdempotencyStore _idempotencyStore =
        idempotencyStore ?? new InMemoryDecisionIdempotencyStore();

    /// <inheritdoc/>
    public string Source => "Muonroi.RuleEngine.Runtime.RuleEngine";

    private readonly List<(IRule<T> Rule, RuleDescriptor Descriptor)> _rules = [];
    private readonly ConcurrentDictionary<string, CachedExecutionPlan> _executionPlanCache =
        new(StringComparer.OrdinalIgnoreCase);
    private int _rulesVersion;
    private const int MaxExecutionPlanCacheEntries = 1024;

    private static readonly Meter _meter = new("Muonroi.BuildingBlock.RuleEngine");

    private static readonly Counter<long> _failures =
        _meter.CreateCounter<long>("rule_failures", description: "Number of failed rule executions");

    private static readonly Histogram<double> _durations =
        _meter.CreateHistogram<double>("rule_duration_ms", "ms", "Rule execution duration");
    private readonly ISystemExecutionContextAccessor _executionContext =
        executionContextAccessor ?? new SystemExecutionContextAccessor();

    /// <summary>Adds a rule with an explicit descriptor.</summary>
    /// <param name="rule">The rule instance to register.</param>
    /// <param name="descriptor">The rule descriptor metadata.</param>
    /// <returns>The current engine instance.</returns>
    public RuleEngine<T> AddRule(IRule<T> rule, RuleDescriptor descriptor)
    {
        _rules.Add((rule, descriptor));
        InvalidateExecutionPlans();
        return this;
    }

    /// <summary>Adds a rule and generates a descriptor automatically.</summary>
    /// <param name="rule">The rule instance to register.</param>
    /// <returns>The current engine instance.</returns>
    public RuleEngine<T> AddRule(IRule<T> rule)
    {
        string code = GenerateRuleCode(rule);
        return AddRule(rule, new RuleDescriptor(code, rule.GetType().Name, string.Empty, rule.Type));
    }

    /// <summary>Removes a registered rule by code.</summary>
    /// <param name="ruleCode">The rule code to remove.</param>
    /// <returns><c>true</c> when a rule was removed.</returns>
    public bool RemoveRule(string ruleCode)
    {
        if (string.IsNullOrWhiteSpace(ruleCode))
        {
            return false;
        }

        int removed = _rules.RemoveAll(x =>
            string.Equals(x.Descriptor.Code, ruleCode, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            InvalidateExecutionPlans();
        }

        return removed > 0;
    }

    private string GenerateRuleCode(IRule<T> rule)
    {
        string baseCode;
        try
        {
            baseCode = rule.Code;
            if (string.IsNullOrWhiteSpace(baseCode))
            {
                MGuard.Fail<object>("Rule code cannot be empty");
            }
        }
        catch
        {
            int index = _rules.Count(r => r.Rule.GetType() == rule.GetType()) + 1;
            baseCode = $"{rule.GetType().Name}_{index}";
        }

        string code = baseCode;
        int suffix = 1;
        while (_rules.Any(r => r.Descriptor.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
        {
            code = $"{baseCode}_{suffix++}";
        }

        return code;
    }

    /// <summary>Returns the registered rule descriptors.</summary>
    /// <returns>The rule catalog.</returns>
    public IEnumerable<RuleDescriptor> GetCatalog()
    {
        return _rules.Select(r => r.Descriptor);
    }

    private static List<(IRule<T> Rule, RuleDescriptor Descriptor)> OrderRules(
        IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> rules)
    {
        Dictionary<string, (IRule<T> Rule, RuleDescriptor Descriptor)> dict =
            rules.ToDictionary(r => r.Descriptor.Code, StringComparer.OrdinalIgnoreCase);

        HashSet<string> visiting = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        List<(IRule<T>, RuleDescriptor)> result = [];

        void Visit(string code)
        {
            if (visited.Contains(code))
            {
                return;
            }

            if (!visiting.Add(code))
            {
                MGuard.Fail<object>($"Circular rule dependency detected for '{code}'.", "CIRCULAR_DEPENDENCY");
            }

            if (!dict.TryGetValue(code, out (IRule<T> Rule, RuleDescriptor Descriptor) entry))
            {
                MGuard.Fail<object>("Rule", code);
            }

            foreach (string dep in entry.Descriptor.DependsOn)
            {
                if (!dict.ContainsKey(dep))
                {
                    MGuard.Fail<object>("RuleDependency", dep);
                }

                Visit(dep);
            }

            visiting.Remove(code);
            visited.Add(code);
            result.Add(entry);
        }

        foreach (string? code in dict.Values.OrderBy(r => r.Descriptor.Order).Select(r => r.Descriptor.Code))
        {
            Visit(code);
        }

        return result;
    }

    /// <summary>Executes rules for the provided context.</summary>
    /// <param name="context">The rule execution context.</param>
    /// <param name="ruleTypes">Optional hook points to filter by.</param>
    public Task ExecuteAsync(T context, params RuleType[] ruleTypes)
    {
        return ExecuteAsync(context, null, CancellationToken.None, ruleTypes);
    }

    /// <summary>Executes rules for the provided context with cancellation support.</summary>
    /// <param name="context">The rule execution context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="ruleTypes">Optional hook points to filter by.</param>
    public Task ExecuteAsync(T context, CancellationToken cancellationToken, params RuleType[] ruleTypes)
    {
        return ExecuteAsync(context, null, cancellationToken, ruleTypes);
    }

    /// <summary>Executes rules for the provided context and selected rule codes.</summary>
    /// <param name="context">The rule execution context.</param>
    /// <param name="selectedRuleCodes">Optional explicit rule codes to execute.</param>
    /// <param name="ruleTypes">Optional hook points to filter by.</param>
    public Task ExecuteAsync(T context, IEnumerable<string>? selectedRuleCodes, params RuleType[] ruleTypes)
    {
        return ExecuteAsync(context, selectedRuleCodes, CancellationToken.None, ruleTypes);
    }

    // Update all calls to ExecuteRulesAsync to pass the cancellationToken parameter
    /// <summary>Executes rules for the provided context and selection criteria.</summary>
    /// <param name="context">The rule execution context.</param>
    /// <param name="selectedRuleCodes">Optional explicit rule codes to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="ruleTypes">Optional hook points to filter by.</param>
    public async Task ExecuteAsync(
        T context,
        IEnumerable<string>? selectedRuleCodes,
        CancellationToken cancellationToken,
        params RuleType[] ruleTypes)
    {
        if (context is ITransactionalRuleContext { HasActiveTransaction: false } transactional)
        {
            await using IDbContextTransaction? tx = await transactional.BeginTransactionAsync().ConfigureAwait(false);
            try
            {
                await ExecuteRulesAsync(context, selectedRuleCodes, ruleTypes, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (tx is not null)
                {
                    await transactional.CommitTransactionAsync(tx).ConfigureAwait(false);
                }
            }
            catch
            {
                transactional.RollbackTransaction();
                throw;
            }

            return;
        }

        await ExecuteRulesAsync(context, selectedRuleCodes, ruleTypes, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        T context,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteWithTraceAsync(context, null, initialFacts, cancellationToken);
    }

    /// <summary>
    /// Executes rules like <see cref="ExecuteAsync(T, IEnumerable{string}, CancellationToken, RuleType[])"/>
    /// but returns final facts plus the <see cref="DecisionTrace"/> explanation tree
    /// (applied / error / skipped per registered rule, timing, and before/after fact
    /// changes when the context carries a <see cref="FactBag"/> — a
    /// <see cref="FactBagRuleContext"/> or a <see cref="FactBag"/> itself).
    /// Unlike <c>ExecuteAsync</c>, a rule failure is reported in the result instead
    /// of thrown, so the trace is always available. This engine only invokes
    /// <see cref="IRule{T}.ExecuteAsync"/>, so it cannot observe a rule's
    /// evaluated-but-not-applied outcome; successful rules count as applied.
    /// </summary>
    /// <param name="context">The rule execution context.</param>
    /// <param name="selectedRuleCodes">Optional explicit rule codes to execute.</param>
    /// <param name="initialFacts">Optional facts seeded into the context fact bag before execution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="ruleTypes">Optional rule types to filter by.</param>
    /// <returns>Unified execution result including the trace.</returns>
    public Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        T context,
        IEnumerable<string>? selectedRuleCodes,
        IReadOnlyDictionary<string, object?>? initialFacts,
        CancellationToken cancellationToken,
        params RuleType[] ruleTypes)
        => ExecuteTracedCoreAsync(context, selectedRuleCodes, initialFacts, limits: null, cancellationToken, ruleTypes);

    /// <inheritdoc/>
    public Task<DecisionExecutionResult> ExecuteAsync(
        T context,
        DecisionExecutionOptions options,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(options);
        string tenantId = ResolveContextTenantId(context) ?? _executionContext.Get().TenantId ?? "-";
        string scopedKey = $"exec-trace-runtime|{Source}|{typeof(T).FullName}|{tenantId}|{options.IdempotencyKey}";
        return IdempotentDecisionExecution.ExecuteAsync(
            _idempotencyStore,
            scopedKey,
            options,
            token => ExecuteTracedCoreAsync(
                context, selectedRuleCodes: null, initialFacts, options.Limits, token, ruleTypes: []),
            cancellationToken);
    }

    private async Task<DecisionExecutionResult> ExecuteTracedCoreAsync(
        T context,
        IEnumerable<string>? selectedRuleCodes,
        IReadOnlyDictionary<string, object?>? initialFacts,
        RuleExecutionLimits? limits,
        CancellationToken cancellationToken,
        RuleType[] ruleTypes)
    {
        FactBag? contextFacts = ResolveFactBag(context);
        if (contextFacts is not null && initialFacts is not null)
        {
            foreach ((string key, object? value) in initialFacts)
            {
                contextFacts.Set<object?>(key, value);
            }
        }

        IReadOnlyDictionary<string, object?> initialSnapshot =
            contextFacts?.Snapshot() ?? new Dictionary<string, object?>();
        List<TraceNode> nodes = [];
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<string> errors = [];
        string? errorKind = null;
        using CancellationTokenSource? timeoutCts = limits?.Timeout is { } timeout
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeoutCts is not null && limits?.Timeout is { } timeoutValue)
        {
            timeoutCts.CancelAfter(timeoutValue);
        }

        CancellationToken executionToken = timeoutCts?.Token ?? cancellationToken;
        try
        {
            if (limits?.MaxFacts is { } maxFacts && contextFacts is not null && contextFacts.Count > maxFacts)
            {
                throw new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxFacts,
                    maxFacts.ToString(CultureInfo.InvariantCulture),
                    contextFacts.Count.ToString(CultureInfo.InvariantCulture));
            }

            if (context is ITransactionalRuleContext { HasActiveTransaction: false } transactional)
            {
                await using IDbContextTransaction? tx = await transactional.BeginTransactionAsync().ConfigureAwait(false);
                try
                {
                    await ExecuteRulesAsync(context, selectedRuleCodes, ruleTypes, nodes, executionToken, limits)
                        .ConfigureAwait(false);
                    if (tx is not null)
                    {
                        await transactional.CommitTransactionAsync(tx).ConfigureAwait(false);
                    }
                }
                catch
                {
                    transactional.RollbackTransaction();
                    throw;
                }
            }
            else
            {
                await ExecuteRulesAsync(context, selectedRuleCodes, ruleTypes, nodes, executionToken, limits)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (limits?.Timeout is not null)
        {
            // Timeout delivered through the token (a rule honoured it):
            // report as an error trace, not as caller cancellation.
            string message = new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.Timeout,
                limits.Timeout.Value.ToString(),
                stopwatch.Elapsed.ToString()).Message;
            errors.Add(message);
            errorKind = IdempotentDecisionExecution.TimeoutErrorKind;
            AddSkippedNodes(nodes, _rules,
                new HashSet<string>(nodes.Select(n => n.Code), StringComparer.OrdinalIgnoreCase),
                $"Execution aborted before this rule ran: {message}");
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            if (ex is RuleExecutionLimitExceededException limit)
            {
                errorKind = limit.Kind == RuleExecutionLimitKind.Timeout
                    ? IdempotentDecisionExecution.TimeoutErrorKind
                    : IdempotentDecisionExecution.LimitExceededErrorKind;
            }
            else if (nodes.Count == 0)
            {
                // Rejected before the execution plan ran (license, cross-tenant, cycle):
                // every registered rule is skipped, root is an error so the
                // unified path does not cache the rejection.
                errorKind = IdempotentDecisionExecution.ExecutionErrorKind;
                AddSkippedNodes(nodes, _rules, new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    "Execution rejected before any rule ran.");
            }
        }

        stopwatch.Stop();
        FactBag facts = contextFacts ?? new FactBag();
        TraceNodeBuilder root = new()
        {
            Code = typeof(T).Name,
            Kind = TraceNodeKind.Execution,
            Outcome = errorKind is not null
                ? TraceOutcome.Error
                : errors.Count == 0 ? TraceOutcome.Applied : TraceOutcome.Failed,
            Reason = errors.Count == 0 ? null : string.Join("; ", errors),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Changes = DecisionTraceDiff.Compute(initialSnapshot, facts.AsReadOnly())
        };
        if (errorKind is not null)
        {
            root.SetMetadata(IdempotentDecisionExecution.ErrorKindMetadataKey, errorKind);
        }
        foreach (TraceNode node in nodes)
        {
            root.AddChild(node);
        }

        DecisionTrace trace = new()
        {
            Source = Source,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Root = root.Build()
        };
        return new DecisionExecutionResult(errors.Count == 0, facts, trace, errors);
    }

    private static FactBag? ResolveFactBag(T context) => context switch
    {
        FactBagRuleContext factBagContext => factBagContext.Facts,
        FactBag factBag => factBag,
        _ => null
    };

    private async Task ExecuteRulesAsync(T context, IEnumerable<string>? selectedRuleCodes, RuleType[] ruleTypes,
        List<TraceNode>? traceNodes = null,
        CancellationToken cancellationToken = default,
        RuleExecutionLimits? limits = null)
    {
        licenseGuard?.EnsureFeature(FreeTierFeatures.Premium.RuleEngine);

        // ✅ Security check: cross-tenant access prevention
        string? contextTenantId = ResolveContextTenantId(context);
        if (!string.IsNullOrWhiteSpace(contextTenantId))
        {
            string? current = _executionContext.Get().TenantId;
            if (!string.IsNullOrWhiteSpace(current) &&
                !string.Equals(contextTenantId, current, StringComparison.OrdinalIgnoreCase))
            {
                throw new Muonroi.Core.Abstractions.Exceptions.MUnauthorizedException("Cross tenant rule execution detected.");
            }
        }

        IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> rulesToRun =
            GetRulesToRun(context, selectedRuleCodes, ruleTypes);

        HashSet<string> executed = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> attempted = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<(IRule<T> Rule, RuleDescriptor Descriptor)> plan = GetOrderedPlan(rulesToRun);
        int steps = 0;
        foreach ((IRule<T> rule, RuleDescriptor descriptor) in plan)
        {
            steps++;
            if (limits?.MaxSteps is { } maxSteps && steps > maxSteps)
            {
                var limitExceeded = new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxSteps,
                    maxSteps.ToString(CultureInfo.InvariantCulture),
                    steps.ToString(CultureInfo.InvariantCulture));
                if (traceNodes is not null)
                {
                    AddSkippedNodes(traceNodes, plan, attempted,
                        $"Execution aborted before this rule ran: {limitExceeded.Message}");
                    AddSkippedNodes(traceNodes, _rules, attempted,
                        "Not selected by rule type/code filter, toggle, or activation strategy.");
                }

                throw limitExceeded;
            }

            Stopwatch sw = Stopwatch.StartNew();
            string? tenantId = _executionContext.Get().TenantId;
            DateTimeOffset ruleStartedAt = DateTimeOffset.UtcNow;
            FactBag? contextFacts = traceNodes is null ? null : ResolveFactBag(context);
            IReadOnlyDictionary<string, object?> beforeFacts =
                contextFacts?.Snapshot() ?? new Dictionary<string, object?>();
            List<TraceNode> childNodes = [];
            using IDisposable? traceScope = traceNodes is null
                ? null
                : DecisionTraceScope.Push(new ListTraceSink(childNodes));
            attempted.Add(descriptor.Code);
            try
            {
                await rule.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                logger?.LogInformation("Executed rule {RuleCode} in {Elapsed}ms: PASS", descriptor.Code,
                    sw.ElapsedMilliseconds);
                _durations.Record(
                    sw.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("rule_code", descriptor.Code),
                    new KeyValuePair<string, object?>("result", "pass"),
                    new KeyValuePair<string, object?>("tenant_id", tenantId));
                traceNodes?.Add(BuildRuleNode(descriptor, TraceOutcome.Applied, null,
                    ruleStartedAt, sw.Elapsed, beforeFacts, contextFacts, childNodes));
            }
            catch (Exception ex)
            {
                sw.Stop();
                logger?.LogError(ex, "Executed rule {RuleCode} in {Elapsed}ms: FAIL - {Reason}", descriptor.Code,
                    sw.ElapsedMilliseconds, ex.Message);
                _failures.Add(1,
                    new KeyValuePair<string, object?>("rule_code", descriptor.Code),
                    new KeyValuePair<string, object?>("tenant_id", tenantId));
                _durations.Record(
                    sw.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>("rule_code", descriptor.Code),
                    new KeyValuePair<string, object?>("result", "fail"),
                    new KeyValuePair<string, object?>("tenant_id", tenantId));
                if (traceNodes is not null)
                {
                    traceNodes.Add(BuildRuleNode(descriptor, TraceOutcome.Error, ex.Message,
                        ruleStartedAt, sw.Elapsed, beforeFacts, contextFacts, childNodes));
                    AddSkippedNodes(traceNodes, plan, attempted,
                        "Execution stopped after a rule failure.");
                    AddSkippedNodes(traceNodes, _rules, attempted,
                        "Not selected by rule type/code filter, toggle, or activation strategy.");
                }

                throw;
            }

            executed.Add(descriptor.Code);
            if (limits?.MaxFacts is { } maxFactsAfter
                && ResolveFactBag(context) is { } factsAfter && factsAfter.Count > maxFactsAfter)
            {
                var limitExceeded = new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxFacts,
                    maxFactsAfter.ToString(CultureInfo.InvariantCulture),
                    factsAfter.Count.ToString(CultureInfo.InvariantCulture));
                if (traceNodes is not null)
                {
                    AddSkippedNodes(traceNodes, plan, attempted,
                        $"Execution aborted before this rule ran: {limitExceeded.Message}");
                    AddSkippedNodes(traceNodes, _rules, attempted,
                        "Not selected by rule type/code filter, toggle, or activation strategy.");
                }

                throw limitExceeded;
            }
        }

        if (traceNodes is not null)
        {
            AddSkippedNodes(traceNodes, _rules, attempted,
                "Not selected by rule type/code filter, toggle, or activation strategy.");
        }

        string[] unused = [.. _rules.Select(r => r.Descriptor.Code).Except(executed, StringComparer.OrdinalIgnoreCase)];
        if (unused.Length > 0)
        {
            logger?.Warn("Registered rules not executed: {Rules}", string.Join(", ", unused));
        }
    }

    private static TraceNode BuildRuleNode(
        RuleDescriptor descriptor,
        TraceOutcome outcome,
        string? reason,
        DateTimeOffset startedAt,
        TimeSpan duration,
        IReadOnlyDictionary<string, object?> beforeFacts,
        FactBag? contextFacts,
        List<TraceNode> childNodes)
    {
        TraceNodeBuilder builder = new()
        {
            Code = descriptor.Code,
            Name = descriptor.Name,
            Kind = TraceNodeKind.Rule,
            Outcome = outcome,
            Reason = reason,
            StartedAt = startedAt,
            Duration = duration,
            Changes = contextFacts is null
                ? []
                : DecisionTraceDiff.Compute(beforeFacts, contextFacts.AsReadOnly())
        };
        builder.SetMetadata("ruleType", descriptor.HookPoint.ToString());
        builder.SetMetadata("order", descriptor.Order.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (TraceNode child in childNodes)
        {
            builder.AddChild(child);
        }

        return builder.Build();
    }

    private static void AddSkippedNodes(
        List<TraceNode> traceNodes,
        IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> candidates,
        HashSet<string> attempted,
        string reason)
    {
        foreach ((_, RuleDescriptor descriptor) in candidates)
        {
            if (!attempted.Add(descriptor.Code))
            {
                continue;
            }

            traceNodes.Add(BuildRuleNode(descriptor, TraceOutcome.Skipped, reason,
                DateTimeOffset.UtcNow, TimeSpan.Zero,
                new Dictionary<string, object?>(), null, []));
        }
    }

    private sealed class ListTraceSink(List<TraceNode> children) : IDecisionTraceSink
    {
        public void AddChild(TraceNode node) => children.Add(node);
    }

    private IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> GetRulesToRun(
        T context,
        IEnumerable<string>? selectedRuleCodes,
        RuleType[] ruleTypes)
    {
        IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> rules = _rules;

        if (ruleTypes is { Length: > 0 })
        {
            rules = rules.Where(r => ruleTypes.Contains(r.Descriptor.HookPoint));
        }

        if (selectedRuleCodes != null && selectedRuleCodes.Any())
        {
            HashSet<string> set = new(selectedRuleCodes, StringComparer.OrdinalIgnoreCase);
            rules = rules.Where(r => set.Contains(r.Descriptor.Code));
        }

        if (options?.CurrentValue?.RuleToggles?.Count > 0)
        {
            Dictionary<string, bool> toggles = options.CurrentValue.RuleToggles;
            rules = rules.Where(r =>
                !toggles.TryGetValue(r.Descriptor.Code, out bool enabled) || enabled);
        }

        // Tenant-specific feature flags override global toggles
        if (options?.CurrentValue?.TenantRuleToggles?.Count > 0)
        {
            string? tenant = _executionContext.Get().TenantId;
            if (!string.IsNullOrWhiteSpace(tenant) &&
                options.CurrentValue.TenantRuleToggles.TryGetValue(tenant, out Dictionary<string, bool>? tenantToggles))
            {
                rules = rules.Where(r =>
                    !tenantToggles.TryGetValue(r.Descriptor.Code, out bool enabled) || enabled);
            }
        }

        if (activation is not null)
        {
            rules = rules.Where(r => activation.IsActive(r.Rule, context));
        }

        return rules;
    }

    private IReadOnlyList<(IRule<T> Rule, RuleDescriptor Descriptor)> GetOrderedPlan(
        IEnumerable<(IRule<T> Rule, RuleDescriptor Descriptor)> rules)
    {
        (IRule<T> Rule, RuleDescriptor Descriptor)[] snapshot = rules as (IRule<T> Rule, RuleDescriptor Descriptor)[] ?? [.. rules];
        if (snapshot.Length <= 1)
        {
            return snapshot;
        }

        string key = BuildPlanCacheKey(snapshot);
        int version = Volatile.Read(ref _rulesVersion);
        if (_executionPlanCache.TryGetValue(key, out CachedExecutionPlan? cached) && cached.Version == version)
        {
            return cached.Plan;
        }

        List<(IRule<T> Rule, RuleDescriptor Descriptor)> ordered = OrderRules(snapshot);
        _executionPlanCache[key] = new CachedExecutionPlan(version, ordered);
        if (_executionPlanCache.Count > MaxExecutionPlanCacheEntries)
        {
            _executionPlanCache.Clear();
            _executionPlanCache[key] = new CachedExecutionPlan(version, ordered);
        }

        return ordered;
    }

    private static string BuildPlanCacheKey(IReadOnlyList<(IRule<T> Rule, RuleDescriptor Descriptor)> rules)
    {
        return string.Join("|", rules
            .Select(r => r.Descriptor.Code)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase));
    }

    private void InvalidateExecutionPlans()
    {
        Interlocked.Increment(ref _rulesVersion);
        _executionPlanCache.Clear();
    }

    private static string? ResolveContextTenantId(T context)
    {
        if (context is null)
        {
            return null;
        }

        PropertyInfo? tenantIdProperty = context.GetType().GetProperty(
            "TenantId",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (tenantIdProperty?.GetValue(context) is not string tenantId)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;
    }

    private sealed record CachedExecutionPlan(
        int Version,
        IReadOnlyList<(IRule<T> Rule, RuleDescriptor Descriptor)> Plan);
}
