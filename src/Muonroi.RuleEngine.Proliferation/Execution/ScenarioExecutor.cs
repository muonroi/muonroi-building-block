namespace Muonroi.RuleEngine.Proliferation.Execution;

/// <summary>
/// Executes a proliferation scenario against the rules engine.
/// </summary>
public sealed class ScenarioExecutor(
    RulesEngineService rulesEngineService,
    IRuleSetStore ruleSetStore,
    ISystemExecutionContextAccessor executionContextAccessor,
    ProliferationOptions options,
    IMLog<ScenarioExecutor>? logger = null) : IScenarioExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string DefaultContextType = MGuard.NotNull(typeof(Dictionary<string, object?>).FullName);

    /// <summary>Executes the scenario and records the outcome.</summary>
    public async Task<ScenarioResult> ExecuteAsync(NeuronScenario scenario, CancellationToken ct = default)
    {
        Stopwatch sw = Stopwatch.StartNew();
        ISystemExecutionContext previousContext = executionContextAccessor.Get();
        string? previousTenantId = TenantContext.CurrentTenantId;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.ScenarioExecutionTimeoutSeconds));

        try
        {
            if (!string.IsNullOrWhiteSpace(scenario.TenantId))
            {
                TenantContext.CurrentTenantId = scenario.TenantId;
            }

            string ruleSetJson = !string.IsNullOrWhiteSpace(scenario.GeneratedRuleFlowGraph)
                ? scenario.GeneratedRuleFlowGraph
                : await GetRuleSetJsonAsync(scenario.SeedRuleCode, timeoutCts.Token);

            FactBag factBag = await rulesEngineService.DryRunAsync(
                scenario.SeedRuleCode,
                ruleSetJson,
                scenario.InputFacts,
                contextType: DefaultContextType,
                cancellationToken: timeoutCts.Token);

            OrchestratorResult result = BuildOrchestratorResult(factBag, ruleSetJson, logger);

            sw.Stop();

            string actualBehavior = result.IsSuccess ? "passed" : $"failed: {string.Join("; ", result.Errors)}";
            bool matchesExpectation = EvaluateExpectation(scenario.ExpectedBehavior, result);

            JsonElement outputFacts = JsonSerializer.SerializeToElement(
                result.Facts.AsReadOnly(), JsonOptions);

            return new ScenarioResult
            {
                ScenarioId = scenario.Id,
                IsSuccess = result.IsSuccess,
                MatchesExpectation = matchesExpectation,
                ActualBehavior = actualBehavior,
                OutputFacts = outputFacts,
                Errors = result.Errors,
                Duration = sw.Elapsed,
                ExecutedAt = DateTimeOffset.UtcNow
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            logger?.Warn("Scenario {ScenarioId} timed out after {Timeout}s",
                scenario.Id, options.ScenarioExecutionTimeoutSeconds);
            return new ScenarioResult
            {
                ScenarioId = scenario.Id,
                IsSuccess = false,
                MatchesExpectation = false,
                ActualBehavior = "timeout",
                Errors = [$"Execution timed out after {options.ScenarioExecutionTimeoutSeconds}s"],
                Duration = sw.Elapsed,
                ExecutedAt = DateTimeOffset.UtcNow
            };
        }
        catch (MInternalException ex) when (IsRuleEvaluationFailureException(ex))
        {
            sw.Stop();
            logger?.Debug("Scenario {ScenarioId} rejected by rule evaluation: {Reason}", scenario.Id, ex.Message);

            OrchestratorResult failedResult = OrchestratorResult.Failure(
                ExecutionMode.BestEffort,
                new FactBag(),
                new Dictionary<string, RuleResult>(StringComparer.OrdinalIgnoreCase),
                [ex.Message],
                []);

            JsonElement emptyOutputFacts = JsonSerializer.SerializeToElement(
                new Dictionary<string, object?>(), JsonOptions);

            return new ScenarioResult
            {
                ScenarioId = scenario.Id,
                IsSuccess = false,
                MatchesExpectation = EvaluateExpectation(scenario.ExpectedBehavior, failedResult),
                ActualBehavior = $"failed: {ex.Message}",
                OutputFacts = emptyOutputFacts,
                Errors = [ex.Message],
                Duration = sw.Elapsed,
                ExecutedAt = DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger?.Error(ex, "Scenario {ScenarioId} execution error", scenario.Id);
            return new ScenarioResult
            {
                ScenarioId = scenario.Id,
                IsSuccess = false,
                MatchesExpectation = false,
                ActualBehavior = $"error: {ex.Message}",
                Errors = [ex.Message],
                Duration = sw.Elapsed,
                ExecutedAt = DateTimeOffset.UtcNow
            };
        }
        finally
        {
            executionContextAccessor.Set(previousContext);
            TenantContext.CurrentTenantId = previousTenantId;
        }
    }

    /// <summary>Loads the active ruleset JSON for a workflow.</summary>
    private async Task<string> GetRuleSetJsonAsync(string workflowName, CancellationToken ct)
    {
        string? json = await ruleSetStore.GetAsync(workflowName, version: null, ct);
        return MGuard.Found(string.IsNullOrWhiteSpace(json) ? null : json, "Ruleset", workflowName);
    }

    /// <summary>Evaluates whether the result matched the expected behavior.</summary>
    internal static bool EvaluateExpectation(string? expectedBehavior, OrchestratorResult result)
    {
        if (string.IsNullOrWhiteSpace(expectedBehavior)) return true;

        string expected = expectedBehavior.ToLowerInvariant().Trim();

        if (expected.StartsWith("should pass", StringComparison.Ordinal) ||
            expected.StartsWith("should succeed", StringComparison.Ordinal))
        {
            return result.IsSuccess;
        }

        if (expected.StartsWith("should fail", StringComparison.Ordinal) ||
            expected.StartsWith("should reject", StringComparison.Ordinal) ||
            expected.StartsWith("should be rejected", StringComparison.Ordinal) ||
            expected.StartsWith("should deny", StringComparison.Ordinal))
        {
            return !result.IsSuccess;
        }

        return result.IsSuccess;
    }

    /// <summary>
    /// Inspects a dry-run <see cref="FactBag"/> and constructs either a successful or failed
    /// <see cref="OrchestratorResult"/> based on graph node state, routed failures, and explicit error facts.
    /// </summary>
    internal static OrchestratorResult BuildOrchestratorResult(
        FactBag factBag,
        string? ruleSetJson = null,
        IMLog<ScenarioExecutor>? logger = null)
    {
        IReadOnlyDictionary<string, object?> facts = factBag.AsReadOnly();
        Dictionary<string, RuleResult> ruleResults = new(StringComparer.OrdinalIgnoreCase);
        List<string> errors = [];

        Dictionary<string, List<string>> onFalseTargetsBySource = ExtractOnFalseTargets(ruleSetJson, logger);

        // 1. Inspect explicit error/failure facts at top level
        InspectExplicitFailureFacts(facts, errors);

        // 2. Inspect graph node execution markers (__graph.node.{nodeId}.*)
        const string graphNodePrefix = "__graph.node.";
        const string executedSuffix = ".executed";
        HashSet<string> executedNodes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> passedNodes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> erroredNodes = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string key, object? val) in facts)
        {
            if (key.StartsWith(graphNodePrefix, StringComparison.OrdinalIgnoreCase) &&
                key.EndsWith(executedSuffix, StringComparison.OrdinalIgnoreCase))
            {
                string nodeId = key[graphNodePrefix.Length..^executedSuffix.Length];
                if (!string.IsNullOrWhiteSpace(nodeId) && IsTruthy(val))
                {
                    executedNodes.Add(nodeId);
                }
            }
        }

        foreach (string nodeId in executedNodes)
        {
            bool passed = facts.TryGetValue($"__graph.node.{nodeId}.passed", out object? passedVal) && IsTruthy(passedVal);
            bool errored = facts.TryGetValue($"__graph.node.{nodeId}.errored", out object? erroredVal) && IsTruthy(erroredVal);

            if (passed && !errored)
            {
                passedNodes.Add(nodeId);
                ruleResults[nodeId] = RuleResult.Passed();
            }
            else if (errored)
            {
                erroredNodes.Add(nodeId);
            }
        }

        foreach (string nodeId in executedNodes)
        {
            if (passedNodes.Contains(nodeId))
            {
                continue;
            }

            string nodeMessage = ExtractGraphNodeMessage(facts, nodeId)
                ?? (erroredNodes.Contains(nodeId)
                    ? $"Node '{nodeId}' errored during execution."
                    : $"Node '{nodeId}' evaluated to false.");

            if (!erroredNodes.Contains(nodeId) &&
                errors.Count == 0 &&
                IsHandledByPassingOnFalseBranch(nodeId, onFalseTargetsBySource, executedNodes, passedNodes))
            {
                ruleResults[nodeId] = RuleResult.Passed();
                continue;
            }

            ruleResults[nodeId] = RuleResult.Failure(nodeMessage);
            AddUniqueError(errors, nodeMessage);
        }

        // 3. Inspect __graph.routedFailures if present
        if (facts.TryGetValue("__graph.routedFailures", out object? routedObj) && routedObj is not null)
        {
            InspectRoutedFailures(routedObj, onFalseTargetsBySource, executedNodes, passedNodes, ruleResults, errors);
        }

        // 4. Inspect terminal "result" summary payload if present
        if (facts.TryGetValue("result", out object? resultObj) && resultObj is not null)
        {
            InspectResultSummaryObject(resultObj, errors);
        }

        // 5. Legacy workflow check: if ruleset defines OnSuccess output actions and FactBag is completely empty, no rule matched
        if (errors.Count == 0 && facts.Count == 0 && !string.IsNullOrWhiteSpace(ruleSetJson) &&
            LegacyWorkflowDefinesOutputActions(ruleSetJson, logger))
        {
            errors.Add("No rules matched in legacy workflow.");
        }

        return errors.Count > 0
            ? OrchestratorResult.Failure(ExecutionMode.BestEffort, factBag, ruleResults, errors, [])
            : OrchestratorResult.Success(ExecutionMode.BestEffort, factBag, ruleResults);
    }

    private static readonly HashSet<string> FalseIndicatesFailureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isPass",
        "passed",
        "isValid",
        "valid",
        "approved"
    };

    private static readonly HashSet<string> TrueIndicatesFailureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "__rule.failed",
        "ruleFailed",
        "failed",
        "isError",
        "errored",
        "rejected",
        "cancelOperation"
    };

    private static readonly HashSet<string> ErrorMessageKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "__error",
        "error",
        "errorMessage",
        "errorCode",
        "failureReason",
        "cancellationReason",
        "validationError"
    };

    private static readonly HashSet<string> ErrorCollectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "__errors",
        "errors",
        "validationErrors"
    };

    private static readonly HashSet<string> FailureStatusStrings = new(StringComparer.OrdinalIgnoreCase)
    {
        "failed",
        "rejected",
        "error",
        "denied",
        "invalid"
    };

    private static void InspectExplicitFailureFacts(
        IReadOnlyDictionary<string, object?> facts,
        List<string> errors)
    {
        foreach ((string key, object? value) in facts)
        {
            if (key.StartsWith("__graph.", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("__trace.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (FalseIndicatesFailureKeys.Contains(key) && IsExplicitFalse(value))
            {
                AddUniqueError(errors, $"Fact '{key}' indicated failure (false).");
                continue;
            }

            if (TrueIndicatesFailureKeys.Contains(key) && IsTruthy(value))
            {
                AddUniqueError(errors, $"Fact '{key}' indicated failure (true).");
                continue;
            }

            if (ErrorMessageKeys.Contains(key))
            {
                string? msg = ExtractNonEmptyString(value);
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    AddUniqueError(errors, msg);
                }

                continue;
            }

            if (ErrorCollectionKeys.Contains(key))
            {
                foreach (string err in ExtractStringCollection(value))
                {
                    AddUniqueError(errors, err);
                }

                continue;
            }

            if ((string.Equals(key, "status", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(key, "outcome", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(key, "evaluationResult", StringComparison.OrdinalIgnoreCase)) &&
                ExtractNonEmptyString(value) is string statusStr &&
                FailureStatusStrings.Contains(statusStr.Trim()))
            {
                AddUniqueError(errors, $"Fact '{key}' reported '{statusStr.Trim()}'.");
            }
        }
    }

    private static void InspectRoutedFailures(
        object routedObj,
        Dictionary<string, List<string>> onFalseTargetsBySource,
        HashSet<string> executedNodes,
        HashSet<string> passedNodes,
        Dictionary<string, RuleResult> ruleResults,
        List<string> errors)
    {
        if (routedObj is System.Collections.IEnumerable enumerable and not string)
        {
            foreach (object? item in enumerable)
            {
                if (item is IReadOnlyDictionary<string, object?> roDict)
                {
                    ProcessRoutedFailureEntry(roDict.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase),
                        onFalseTargetsBySource, executedNodes, passedNodes, ruleResults, errors);
                }
                else if (item is IDictionary<string, object?> dict)
                {
                    ProcessRoutedFailureEntry(dict, onFalseTargetsBySource, executedNodes, passedNodes, ruleResults, errors);
                }
            }
        }
    }

    private static void ProcessRoutedFailureEntry(
        IDictionary<string, object?> entry,
        Dictionary<string, List<string>> onFalseTargetsBySource,
        HashSet<string> executedNodes,
        HashSet<string> passedNodes,
        Dictionary<string, RuleResult> ruleResults,
        List<string> errors)
    {
        string nodeId = entry.TryGetValue("nodeId", out object? idVal) && idVal is not null
            ? idVal.ToString() ?? "unknown"
            : "unknown";

        if (errors.Count == 0 &&
            IsHandledByPassingOnFalseBranch(nodeId, onFalseTargetsBySource, executedNodes, passedNodes))
        {
            return;
        }

        List<string> nodeErrors = entry.TryGetValue("errors", out object? errVal)
            ? ExtractStringCollection(errVal)
            : [];

        if (nodeErrors.Count == 0)
        {
            nodeErrors.Add($"Routed failure at node '{nodeId}'.");
        }

        ruleResults[nodeId] = RuleResult.Failure([.. nodeErrors]);
        foreach (string err in nodeErrors)
        {
            AddUniqueError(errors, err);
        }
    }

    private static void InspectResultSummaryObject(object resultObj, List<string> errors)
    {
        if (resultObj is IReadOnlyDictionary<string, object?> roDict)
        {
            InspectResultDictionary(roDict, errors);
        }
        else if (resultObj is IDictionary<string, object?> dict)
        {
            InspectResultDictionary(
                dict.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase),
                errors);
        }
        else if (resultObj is JsonElement je && je.ValueKind == JsonValueKind.Object)
        {
            bool failed = (je.TryGetProperty("isPass", out JsonElement isPassEl) && isPassEl.ValueKind == JsonValueKind.False) ||
                          (je.TryGetProperty("isSuccess", out JsonElement isSuccEl) && isSuccEl.ValueKind == JsonValueKind.False);
            string? errCode = je.TryGetProperty("errorCode", out JsonElement ecEl) && ecEl.ValueKind == JsonValueKind.String
                ? ecEl.GetString()
                : null;
            if (failed || !string.IsNullOrWhiteSpace(errCode))
            {
                string? msg = je.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String
                    ? msgEl.GetString()
                    : null;
                AddUniqueError(errors, !string.IsNullOrWhiteSpace(msg) ? msg : errCode ?? "Rule evaluation returned isPass=false.");
            }
        }
    }

    private static void InspectResultDictionary(IReadOnlyDictionary<string, object?> dict, List<string> errors)
    {
        bool failed = (dict.TryGetValue("isPass", out object? isPassVal) && IsExplicitFalse(isPassVal)) ||
                      (dict.TryGetValue("isSuccess", out object? isSuccVal) && IsExplicitFalse(isSuccVal));
        string? errCode = dict.TryGetValue("errorCode", out object? ecVal) ? ExtractNonEmptyString(ecVal) : null;

        if (failed || !string.IsNullOrWhiteSpace(errCode))
        {
            string? msg = dict.TryGetValue("message", out object? msgVal) ? ExtractNonEmptyString(msgVal) : null;
            AddUniqueError(errors, !string.IsNullOrWhiteSpace(msg) ? msg : errCode ?? "Rule evaluation returned isPass=false.");
        }
    }

    private static string? ExtractGraphNodeMessage(IReadOnlyDictionary<string, object?> facts, string nodeId)
    {
        if (!facts.TryGetValue($"__graph.node.{nodeId}.result", out object? nodeResult) || nodeResult is null)
        {
            return null;
        }

        if (nodeResult is IReadOnlyDictionary<string, object?> roDict &&
            roDict.TryGetValue("message", out object? msgVal))
        {
            return ExtractNonEmptyString(msgVal);
        }

        if (nodeResult is IDictionary<string, object?> dict &&
            dict.TryGetValue("message", out object? dictMsgVal))
        {
            return ExtractNonEmptyString(dictMsgVal);
        }

        return null;
    }

    private static bool IsHandledByPassingOnFalseBranch(
        string nodeId,
        Dictionary<string, List<string>> onFalseTargetsBySource,
        HashSet<string> executedNodes,
        HashSet<string> passedNodes)
    {
        if (!onFalseTargetsBySource.TryGetValue(nodeId, out List<string>? targets) || targets.Count == 0)
        {
            return false;
        }

        return targets.Any(target => executedNodes.Contains(target) && passedNodes.Contains(target));
    }

    private static Dictionary<string, List<string>> ExtractOnFalseTargets(
        string? ruleSetJson,
        IMLog<ScenarioExecutor>? logger)
    {
        Dictionary<string, List<string>> map = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(ruleSetJson))
        {
            return map;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(ruleSetJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            JsonElement graphRoot = root.TryGetProperty("flowGraph", out JsonElement fg) && fg.ValueKind == JsonValueKind.Object
                ? fg
                : root.TryGetProperty("FlowGraph", out JsonElement fgUpper) && fgUpper.ValueKind == JsonValueKind.Object
                    ? fgUpper
                    : root;

            if ((!graphRoot.TryGetProperty("edges", out JsonElement edgesEl) &&
                 !graphRoot.TryGetProperty("Edges", out edgesEl)) ||
                edgesEl.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (JsonElement edge in edgesEl.EnumerateArray())
            {
                if (edge.ValueKind != JsonValueKind.Object) continue;
                string? edgeType = edge.TryGetProperty("edgeType", out JsonElement etEl) ? etEl.GetString()
                    : edge.TryGetProperty("EdgeType", out JsonElement etUpper) ? etUpper.GetString() : null;
                if (!string.Equals(edgeType, "on-false", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? source = edge.TryGetProperty("source", out JsonElement srcEl) ? srcEl.GetString()
                    : edge.TryGetProperty("Source", out JsonElement srcUpper) ? srcUpper.GetString() : null;
                string? target = edge.TryGetProperty("target", out JsonElement tgtEl) ? tgtEl.GetString()
                    : edge.TryGetProperty("Target", out JsonElement tgtUpper) ? tgtUpper.GetString() : null;

                if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
                {
                    continue;
                }

                if (!map.TryGetValue(source, out List<string>? targets))
                {
                    targets = [];
                    map[source] = targets;
                }

                targets.Add(target);
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug("Unable to parse ruleset JSON for on-false edge inspection: {Message}", ex.Message);
        }

        return map;
    }

    private static bool LegacyWorkflowDefinesOutputActions(
        string ruleSetJson,
        IMLog<ScenarioExecutor>? logger)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(ruleSetJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("flowGraph", out _) || root.TryGetProperty("FlowGraph", out _))
            {
                return false;
            }

            if ((!root.TryGetProperty("Rules", out JsonElement rulesEl) &&
                 !root.TryGetProperty("rules", out rulesEl)) ||
                rulesEl.ValueKind != JsonValueKind.Array ||
                rulesEl.GetArrayLength() == 0)
            {
                return false;
            }

            foreach (JsonElement rule in rulesEl.EnumerateArray())
            {
                if (rule.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if ((rule.TryGetProperty("Actions", out JsonElement actionsEl) ||
                     rule.TryGetProperty("actions", out actionsEl)) &&
                    actionsEl.ValueKind == JsonValueKind.Object &&
                    (actionsEl.TryGetProperty("OnSuccess", out _) || actionsEl.TryGetProperty("onSuccess", out _)))
                {
                    return true;
                }
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug("Unable to inspect legacy workflow JSON for output actions: {Message}", ex.Message);
        }

        return false;
    }

    private static bool IsRuleEvaluationFailureException(MInternalException ex)
    {
        string msg = ex.Message;
        return !msg.Contains("is not registered", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("unknown rule code", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("no rule implementations", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("not available", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("Invalid or empty graph JSON", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("requires 'contextType'", StringComparison.OrdinalIgnoreCase)
            && !msg.Contains("context type mismatch", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTruthy(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        string s when bool.TryParse(s, out bool parsed) => parsed,
        _ => false
    };

    private static bool IsExplicitFalse(object? value) => value switch
    {
        bool b => !b,
        JsonElement { ValueKind: JsonValueKind.False } => true,
        string s when bool.TryParse(s, out bool parsed) => !parsed,
        _ => false
    };

    private static string? ExtractNonEmptyString(object? value) => value switch
    {
        string s when !string.IsNullOrWhiteSpace(s) => s.Trim(),
        JsonElement { ValueKind: JsonValueKind.String } je when !string.IsNullOrWhiteSpace(je.GetString()) => je.GetString()?.Trim(),
        _ => null
    };

    private static List<string> ExtractStringCollection(object? value)
    {
        List<string> items = [];
        switch (value)
        {
            case string single when !string.IsNullOrWhiteSpace(single):
                items.Add(single.Trim());
                break;
            case JsonElement { ValueKind: JsonValueKind.Array } jeArr:
                foreach (JsonElement el in jeArr.EnumerateArray())
                {
                    string? text = el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        items.Add(text.Trim());
                    }
                }
                break;
            case System.Collections.IEnumerable seq when value is not string:
                foreach (object? item in seq)
                {
                    string? text = item?.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        items.Add(text.Trim());
                    }
                }
                break;
        }

        return items;
    }

    private static void AddUniqueError(List<string> errors, string message)
    {
        if (!string.IsNullOrWhiteSpace(message) && !errors.Contains(message, StringComparer.Ordinal))
        {
            errors.Add(message);
        }
    }
}
