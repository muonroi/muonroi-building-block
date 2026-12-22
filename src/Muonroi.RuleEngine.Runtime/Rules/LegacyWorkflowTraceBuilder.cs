namespace Muonroi.RuleEngine.Runtime.Rules;

/// <summary>
/// Builds the full <see cref="DecisionTrace"/> explanation tree for the legacy
/// Microsoft RulesEngine path from its <see cref="RuleResultTree"/> results:
/// one node per rule (applied / not-applied with the expression that decided
/// it / skipped when disabled / error with the exception message), nested
/// child rules for operator rules (And/Or), and before/after fact changes
/// from each rule's action output. The engine reports per-rule outcomes, so
/// no part of the tree has to be synthesized; the only unobservable detail is
/// per-rule timing (the engine executes the whole workflow in one call), so
/// rule nodes carry zero duration and the root carries the total.
/// </summary>
internal static class LegacyWorkflowTraceBuilder
{
    /// <summary>Trace source stamped on legacy workflow traces.</summary>
    public const string Source = "Muonroi.RuleEngine.Runtime.RulesEngineService";

    /// <summary>
    /// Converts legacy rule results into an orchestrator result with facts,
    /// per-rule results, errors and the explanation trace. Rule errors are
    /// reported in the result (error nodes), not thrown — unlike the plain
    /// legacy path, which keeps its throwing behaviour.
    /// </summary>
    public static OrchestratorResult Build(
        string workflowName,
        ExecutionMode executionMode,
        IReadOnlyDictionary<string, object?>? initialFacts,
        Workflow[] workflows,
        IReadOnlyList<RuleResultTree> results,
        DateTimeOffset startedAt,
        TimeSpan duration,
        Func<object, object> normalizeOutput)
    {
        FactBag facts = SeedFacts(initialFacts);
        IReadOnlyDictionary<string, object?> initialSnapshot = facts.Snapshot();
        Dictionary<string, RuleResult> ruleResults = new(StringComparer.OrdinalIgnoreCase);
        List<string> errors = [];
        List<TraceNode> nodes = [];
        int applied = 0;
        int notApplied = 0;
        int errored = 0;

        // The engine omits disabled rules from its results; merge declared
        // rules back in so every declared rule has a node (disabled ones as
        // skipped), in declared order.
        Dictionary<string, Queue<RuleResultTree>> resultsByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (RuleResultTree result in results)
        {
            if (!resultsByName.TryGetValue(result.Rule.RuleName, out Queue<RuleResultTree>? queue))
            {
                queue = new Queue<RuleResultTree>();
                resultsByName[result.Rule.RuleName] = queue;
            }

            queue.Enqueue(result);
        }

        IReadOnlyList<Rule> declared = DeclaredRules(workflows, workflowName);
        List<(Rule Declared, RuleResultTree? Result)> merged = [];
        if (declared.Count > 0)
        {
            foreach (Rule rule in declared)
            {
                RuleResultTree? match = resultsByName.TryGetValue(rule.RuleName, out Queue<RuleResultTree>? queue)
                                        && queue.Count > 0
                    ? queue.Dequeue()
                    : null;
                merged.Add((rule, match));
            }

            foreach (Queue<RuleResultTree> leftover in resultsByName.Values)
            {
                while (leftover.Count > 0)
                {
                    RuleResultTree extra = leftover.Dequeue();
                    merged.Add((extra.Rule, extra));
                }
            }
        }
        else
        {
            merged.AddRange(results.Select(result => (result.Rule, (RuleResultTree?)result)));
        }

        foreach ((Rule declaredRule, RuleResultTree? maybeResult) in merged)
        {
            if (maybeResult is null)
            {
                TraceNodeBuilder skipped = new()
                {
                    Code = declaredRule.RuleName,
                    Kind = TraceNodeKind.Rule,
                    Outcome = TraceOutcome.Skipped,
                    Reason = declaredRule.Enabled
                        ? "Rule was not evaluated by the legacy engine."
                        : "Rule is disabled.",
                    StartedAt = startedAt
                };
                SetRuleMetadata(skipped, declaredRule, isSuccess: null);
                nodes.Add(skipped.Build());
                ruleResults[declaredRule.RuleName] = new RuleResult(true, [])
                    { Outcome = TraceOutcome.Skipped, Reason = skipped.Reason };
                continue;
            }

            RuleResultTree result = maybeResult;
            IReadOnlyDictionary<string, object?> before = facts.Snapshot();
            string? error = LegacyErrorMessage(result);
            if (error is null)
            {
                ApplyOutput(facts, result, normalizeOutput);
            }
            else
            {
                errors.Add(error);
            }

            TraceNode node = BuildNode(
                result, startedAt,
                DecisionTraceDiff.Compute(before, facts.AsReadOnly()));
            nodes.Add(node);
            switch (node.Outcome)
            {
                case TraceOutcome.Applied:
                    applied++;
                    ruleResults[node.Code] = RuleResult.Applied(node.Reason);
                    break;
                case TraceOutcome.Error:
                    errored++;
                    ruleResults[node.Code] = RuleResult.Failure(error ?? node.Reason ?? "Rule execution failed.")
                        with { Outcome = TraceOutcome.Error, Reason = node.Reason };
                    break;
                case TraceOutcome.Skipped:
                    ruleResults[node.Code] = new RuleResult(true, [])
                        { Outcome = TraceOutcome.Skipped, Reason = node.Reason };
                    break;
                default:
                    notApplied++;
                    ruleResults[node.Code] = RuleResult.NotApplied(node.Reason);
                    break;
            }
        }

        TraceNodeBuilder root = new()
        {
            Code = workflowName,
            Kind = TraceNodeKind.Execution,
            Outcome = errors.Count == 0 ? TraceOutcome.Applied : TraceOutcome.Failed,
            Reason = errors.Count == 0
                ? $"Legacy Microsoft RulesEngine workflow: {applied} rule(s) applied, {notApplied} not applied."
                : $"Legacy Microsoft RulesEngine workflow: {applied} rule(s) applied, {notApplied} not applied, " +
                  $"{errored} errored: {string.Join("; ", errors)}",
            StartedAt = startedAt,
            Duration = duration,
            Changes = DecisionTraceDiff.Compute(initialSnapshot, facts.AsReadOnly())
        };
        root.SetMetadata("engine", "Microsoft RulesEngine (legacy)");
        root.SetMetadata("executionMode", executionMode.ToString());
        foreach (TraceNode node in nodes)
        {
            root.AddChild(node);
        }

        OrchestratorResult outcome = errors.Count == 0
            ? OrchestratorResult.Success(executionMode, facts, ruleResults)
            : OrchestratorResult.Failure(executionMode, facts, ruleResults, errors, []);
        return outcome with
        {
            Trace = new DecisionTrace
            {
                Source = Source,
                StartedAt = startedAt,
                Duration = duration,
                Root = root.Build()
            }
        };
    }

    /// <summary>
    /// Builds the failure result for a legacy execution that aborted before
    /// per-rule results were available (limit breach, timeout, engine throw):
    /// root outcome <see cref="TraceOutcome.Error"/> with <c>errorKind</c>
    /// metadata and every declared rule marked skipped with the abort reason.
    /// </summary>
    public static OrchestratorResult Failure(
        string workflowName,
        ExecutionMode executionMode,
        IReadOnlyDictionary<string, object?>? initialFacts,
        Workflow[] workflows,
        string errorKind,
        string message,
        DateTimeOffset startedAt,
        TimeSpan duration)
    {
        FactBag facts = SeedFacts(initialFacts);
        TraceNodeBuilder root = new()
        {
            Code = workflowName,
            Kind = TraceNodeKind.Execution,
            Outcome = TraceOutcome.Error,
            Reason = message,
            StartedAt = startedAt,
            Duration = duration
        };
        root.SetMetadata("engine", "Microsoft RulesEngine (legacy)");
        root.SetMetadata("executionMode", executionMode.ToString());
        root.SetMetadata(IdempotentDecisionExecution.ErrorKindMetadataKey, errorKind);
        foreach (Rule rule in DeclaredRules(workflows, workflowName))
        {
            TraceNodeBuilder node = new()
            {
                Code = rule.RuleName,
                Kind = TraceNodeKind.Rule,
                Outcome = TraceOutcome.Skipped,
                Reason = $"Execution aborted before this rule's outcome was available: {message}",
                StartedAt = startedAt
            };
            SetRuleMetadata(node, rule, isSuccess: null);
            root.AddChild(node.Build());
        }

        return OrchestratorResult.Failure(
            executionMode, facts,
            new Dictionary<string, RuleResult>(StringComparer.OrdinalIgnoreCase),
            [message], []) with
        {
            Trace = new DecisionTrace
            {
                Source = Source,
                StartedAt = startedAt,
                Duration = duration,
                Root = root.Build()
            }
        };
    }

    /// <summary>Total declared rules (including nested operator children) in the named workflow.</summary>
    public static int CountRules(Workflow[] workflows, string workflowName) =>
        DeclaredRules(workflows, workflowName).Sum(CountRuleTree);

    /// <summary>Longest rule expression length in the named workflow (0 when none).</summary>
    public static int MaxExpressionLength(Workflow[] workflows, string workflowName) =>
        DeclaredRules(workflows, workflowName)
            .SelectMany(FlattenRules)
            .Select(rule => rule.Expression?.Length ?? 0)
            .DefaultIfEmpty(0)
            .Max();

    private static int CountRuleTree(Rule rule) =>
        1 + (rule.Rules?.Sum(CountRuleTree) ?? 0);

    private static IEnumerable<Rule> FlattenRules(Rule rule)
    {
        yield return rule;
        foreach (Rule child in rule.Rules ?? [])
        {
            foreach (Rule descendant in FlattenRules(child))
            {
                yield return descendant;
            }
        }
    }

    private static IReadOnlyList<Rule> DeclaredRules(Workflow[] workflows, string workflowName)
    {
        Workflow? workflow = workflows.FirstOrDefault(
            w => string.Equals(w.WorkflowName, workflowName, StringComparison.OrdinalIgnoreCase));
        return workflow?.Rules?.ToList() ?? [];
    }

    private static FactBag SeedFacts(IReadOnlyDictionary<string, object?>? initialFacts)
    {
        FactBag facts = new();
        if (initialFacts is not null)
        {
            foreach ((string key, object? value) in initialFacts)
            {
                facts.Set<object?>(key, value);
            }
        }

        return facts;
    }

    private static string? LegacyErrorMessage(RuleResultTree result)
    {
        // The engine copies Rule.ErrorMessage into ExceptionMessage when a
        // rule simply does not match; that is a not-applied outcome with a
        // caller-supplied reason, not an execution error.
        if (!string.IsNullOrEmpty(result.ExceptionMessage)
            && !string.Equals(result.ExceptionMessage, result.Rule.ErrorMessage, StringComparison.Ordinal))
        {
            return result.ExceptionMessage;
        }

        return result.ActionResult?.Exception?.Message;
    }

    private static void ApplyOutput(
        FactBag facts, RuleResultTree result, Func<object, object> normalizeOutput)
    {
        if (result.ActionResult?.Output is IDictionary<string, object> dict)
        {
            foreach (KeyValuePair<string, object> kv in dict)
            {
                facts[kv.Key] = kv.Value;
            }
        }
        else if (result.ActionResult?.Output is not null)
        {
            facts[result.Rule.RuleName] = normalizeOutput(result.ActionResult.Output);
        }
    }

    private static TraceNode BuildNode(
        RuleResultTree result, DateTimeOffset startedAt, IReadOnlyList<TraceValueChange> changes)
    {
        Rule rule = result.Rule;
        string? error = LegacyErrorMessage(result);
        TraceOutcome outcome;
        string reason;
        if (error is not null)
        {
            outcome = TraceOutcome.Error;
            reason = error;
        }
        else if (!rule.Enabled)
        {
            outcome = TraceOutcome.Skipped;
            reason = "Rule is disabled.";
        }
        else if (result.IsSuccess)
        {
            outcome = TraceOutcome.Applied;
            reason = !string.IsNullOrWhiteSpace(rule.SuccessEvent)
                ? $"Condition matched (success event '{rule.SuccessEvent}')."
                : string.IsNullOrWhiteSpace(rule.Expression)
                    ? "Condition matched."
                    : $"Expression '{rule.Expression}' evaluated to true.";
        }
        else
        {
            outcome = TraceOutcome.NotApplied;
            reason = !string.IsNullOrWhiteSpace(rule.ErrorMessage)
                ? rule.ErrorMessage
                : string.IsNullOrWhiteSpace(rule.Expression)
                    ? "Condition evaluated to false."
                    : $"Expression '{rule.Expression}' evaluated to false.";
        }

        TraceNodeBuilder builder = new()
        {
            Code = rule.RuleName,
            Kind = TraceNodeKind.Rule,
            Outcome = outcome,
            Reason = reason,
            StartedAt = startedAt,
            // The legacy engine runs the whole workflow in one call and does
            // not report per-rule timing; the root carries the total.
            Duration = TimeSpan.Zero,
            Changes = changes
        };
        SetRuleMetadata(builder, rule, result.IsSuccess);
        foreach (RuleResultTree child in result.ChildResults ?? [])
        {
            builder.AddChild(BuildNode(child, startedAt, []));
        }

        return builder.Build();
    }

    private static void SetRuleMetadata(TraceNodeBuilder builder, Rule rule, bool? isSuccess)
    {
        if (!string.IsNullOrWhiteSpace(rule.Expression))
        {
            builder.SetMetadata("expression", rule.Expression);
        }

        if (!string.IsNullOrWhiteSpace(rule.Operator))
        {
            builder.SetMetadata("operator", rule.Operator);
        }

        builder.SetMetadata("ruleExpressionType", rule.RuleExpressionType.ToString());
        builder.SetMetadata("enabled", rule.Enabled.ToString());
        if (!string.IsNullOrWhiteSpace(rule.SuccessEvent))
        {
            builder.SetMetadata("successEvent", rule.SuccessEvent);
        }

        string? actionName = isSuccess switch
        {
            true => rule.Actions?.OnSuccess?.Name,
            false => rule.Actions?.OnFailure?.Name,
            null => null
        };
        if (!string.IsNullOrWhiteSpace(actionName))
        {
            builder.SetMetadata("action", actionName);
        }
    }
}
