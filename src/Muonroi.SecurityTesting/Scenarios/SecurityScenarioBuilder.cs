using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Scenarios;

/// <summary>
/// Immutable execution outcome of a single HTTP step within a declarative multi-step
/// <see cref="SecurityScenarioBuilder"/> business-flow scenario.
/// </summary>
/// <param name="StepName">Logical name of the step (for example <c>CreateOrder</c>).</param>
/// <param name="Method">HTTP method sent.</param>
/// <param name="RequestUri">Resolved relative URI sent after variable interpolation.</param>
/// <param name="Persona">Security persona used to authenticate the step.</param>
/// <param name="RequestBody">Resolved request JSON payload, if any.</param>
/// <param name="StatusCode">Observed HTTP status code.</param>
/// <param name="ResponseBody">Raw HTTP response body text.</param>
/// <param name="ContentType">Response <c>Content-Type</c> media type, if present.</param>
/// <param name="IsSuccess"><see langword="true"/> when <paramref name="StatusCode"/> is HTTP <c>2xx</c> and the body is not a structured error envelope.</param>
public sealed record SecurityFlowStepOutcome(
    string StepName,
    string Method,
    string RequestUri,
    SecurityPersonaDescriptor Persona,
    string? RequestBody,
    int StatusCode,
    string ResponseBody,
    string? ContentType,
    bool IsSuccess);

/// <summary>
/// Fluent builder for authoring custom domain business-logic <see cref="ISecurityAttackScenario"/> probes
/// (single-request probes, synchronized simultaneous concurrency bursts, and declarative multi-step flows)
/// in a few lines of code.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityScenarioBuilder
{
    private static readonly Regex TemplateVariableRegex = new(
        @"\{\{\s*(?<name>[A-Za-z0-9_.-]+)\s*\}\}",
        RegexOptions.Compiled);

    private readonly string _name;
    private readonly string _ruleId;
    private readonly List<IScenarioStep> _steps = [];

    private MSecuritySeverity _severity;
    private string _owaspApi;
    private string _owaspTop10;
    private string _cweId;

    private SecurityScenarioBuilder(string name, string ruleId)
    {
        _name = name;
        _ruleId = ruleId;
        (_severity, _owaspApi, _owaspTop10, _cweId) = ResolveDefaultMetadata(ruleId);
    }

    /// <summary>
    /// Starts building a custom business-logic <see cref="ISecurityAttackScenario"/>.
    /// </summary>
    /// <param name="name">Concise scenario name used for reporting and deduplication.</param>
    /// <param name="ruleId">Canonical rule identifier emitted when a probe flags a vulnerability. Defaults to <see cref="MSecurityRuleIds.MSEC201"/>.</param>
    /// <returns>A new <see cref="SecurityScenarioBuilder"/> instance.</returns>
    public static SecurityScenarioBuilder Create(string name, string ruleId = MSecurityRuleIds.MSEC201)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);

        return new SecurityScenarioBuilder(name, ruleId);
    }

    /// <summary>
    /// Configures the <see cref="MSecuritySeverity"/> assigned to findings emitted by this scenario.
    /// </summary>
    /// <param name="severity">Target finding severity.</param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder WithSeverity(MSecuritySeverity severity)
    {
        _severity = severity;
        return this;
    }

    /// <summary>
    /// Configures the OWASP API Security 2023, OWASP Top 10:2025, and CWE taxonomy tags assigned to findings emitted by this scenario.
    /// </summary>
    /// <param name="owaspApi">OWASP API Security Top 10:2023 identifier (for example <c>API6:2023</c>).</param>
    /// <param name="owaspTop10">OWASP Top 10:2025 identifier (for example <c>A04:2025</c>).</param>
    /// <param name="cweId">CWE identifier (for example <c>CWE-362</c>).</param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder WithTaxonomy(string owaspApi, string owaspTop10, string cweId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owaspApi);
        ArgumentException.ThrowIfNullOrWhiteSpace(owaspTop10);
        ArgumentException.ThrowIfNullOrWhiteSpace(cweId);

        _owaspApi = owaspApi;
        _owaspTop10 = owaspTop10;
        _cweId = cweId;
        return this;
    }

    /// <summary>
    /// Appends a single HTTP probe authenticated as <paramref name="persona"/>.
    /// When <paramref name="vulnerabilityDetector"/> is <see langword="null"/>, any HTTP <c>2xx</c> response
    /// returned to a non-<see cref="SecurityPersonaDescriptor.AuthorizedOwner"/> persona is flagged as vulnerable.
    /// </summary>
    /// <param name="method">HTTP verb to send.</param>
    /// <param name="relativeUri">Target relative URI on the in-process test host.</param>
    /// <param name="persona">Security persona used to authenticate the probe.</param>
    /// <param name="jsonBody">Optional JSON request payload.</param>
    /// <param name="vulnerabilityDetector">
    /// Optional asynchronous evaluator returning non-null finding evidence when the response demonstrates a vulnerability,
    /// or <see langword="null"/> when the endpoint is secure.
    /// </param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder AddProbe(
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string? jsonBody = null,
        Func<SecurityScenarioContext, HttpResponseMessage, string, Task<string?>>? vulnerabilityDetector = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);

        _steps.Add(new SingleProbeStep(method, relativeUri, persona, jsonBody, vulnerabilityDetector));
        return this;
    }

    /// <summary>
    /// Appends a synchronized concurrent burst of <paramref name="concurrency"/> HTTP requests released simultaneously
    /// via a <see cref="TaskCompletionSource"/> launch gate to detect TOCTOU race conditions, double-spend, or quota bypasses.
    /// When <paramref name="vulnerabilityDetector"/> is <see langword="null"/>, the burst is flagged as vulnerable
    /// when more than 1 concurrent request returns HTTP <c>2xx</c> (<c>200</c>–<c>299</c>).
    /// </summary>
    /// <param name="concurrency">Number of simultaneous requests to launch.</param>
    /// <param name="method">HTTP verb to send.</param>
    /// <param name="relativeUri">Target relative URI on the in-process test host.</param>
    /// <param name="persona">Security persona used to authenticate each request in the burst.</param>
    /// <param name="jsonBodyFactory">Optional per-request JSON body factory receiving the zero-based request index.</param>
    /// <param name="vulnerabilityDetector">
    /// Optional asynchronous evaluator receiving all <c>(StatusCode, Body)</c> responses and returning non-null finding
    /// evidence when the burst demonstrates a vulnerability, or <see langword="null"/> when synchronized safely.
    /// </param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder AddConcurrentBurst(
        int concurrency,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        Func<int, string?>? jsonBodyFactory = null,
        Func<SecurityScenarioContext, IReadOnlyList<(int StatusCode, string Body)>, Task<string?>>? vulnerabilityDetector = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);

        _steps.Add(new ConcurrentBurstStep(concurrency, method, relativeUri, persona, jsonBodyFactory, vulnerabilityDetector));
        return this;
    }

    /// <summary>
    /// Appends a declarative multi-step HTTP flow step authenticated as <paramref name="persona"/>,
    /// interpolating <c>{{varName}}</c> placeholders in <paramref name="relativeUriTemplate"/> and
    /// <paramref name="jsonBodyTemplate"/> from the scenario's shared flow variable dictionary.
    /// </summary>
    /// <param name="stepName">Logical step name recorded in flow evidence.</param>
    /// <param name="method">HTTP verb to send.</param>
    /// <param name="relativeUriTemplate">Target relative URI template (supports <c>{{varName}}</c> placeholders).</param>
    /// <param name="persona">Security persona used to authenticate this step.</param>
    /// <param name="jsonBodyTemplate">Optional JSON payload template (supports <c>{{varName}}</c> placeholders).</param>
    /// <param name="extractVariables">Optional callback extracting variables from the step outcome into the shared flow dictionary.</param>
    /// <param name="continueIf">Optional predicate; when it returns <see langword="false"/>, subsequent flow steps are skipped cleanly.</param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder AddFlowStep(
        string stepName,
        HttpMethod method,
        string relativeUriTemplate,
        SecurityPersonaDescriptor persona,
        string? jsonBodyTemplate = null,
        Action<SecurityFlowStepOutcome, IDictionary<string, string>>? extractVariables = null,
        Func<SecurityFlowStepOutcome, bool>? continueIf = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUriTemplate);

        return AddFlowStep(
            stepName,
            method,
            vars => InterpolateTemplate(relativeUriTemplate, vars),
            persona,
            jsonBodyTemplate is not null ? vars => InterpolateTemplate(jsonBodyTemplate, vars) : null,
            extractVariables,
            continueIf);
    }

    /// <summary>
    /// Appends a declarative multi-step HTTP flow step authenticated as <paramref name="persona"/>
    /// with dynamic URI and payload factories backed by the scenario's shared flow variable dictionary.
    /// </summary>
    /// <param name="stepName">Logical step name recorded in flow evidence.</param>
    /// <param name="method">HTTP verb to send.</param>
    /// <param name="relativeUriFactory">Factory producing the relative URI from the shared flow variables.</param>
    /// <param name="persona">Security persona used to authenticate this step.</param>
    /// <param name="jsonBodyFactory">Optional factory producing the JSON request body from the shared flow variables.</param>
    /// <param name="extractVariables">Optional callback extracting variables from the step outcome into the shared flow dictionary.</param>
    /// <param name="continueIf">Optional predicate; when it returns <see langword="false"/>, subsequent flow steps are skipped cleanly.</param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder AddFlowStep(
        string stepName,
        HttpMethod method,
        Func<IReadOnlyDictionary<string, string>, string> relativeUriFactory,
        SecurityPersonaDescriptor persona,
        Func<IReadOnlyDictionary<string, string>, string?>? jsonBodyFactory = null,
        Action<SecurityFlowStepOutcome, IDictionary<string, string>>? extractVariables = null,
        Func<SecurityFlowStepOutcome, bool>? continueIf = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(relativeUriFactory);

        _steps.Add(new DeclarativeFlowStep(
            stepName,
            method,
            relativeUriFactory,
            persona,
            jsonBodyFactory,
            extractVariables,
            continueIf));
        return this;
    }

    /// <summary>
    /// Registers an invariant assertion evaluated across all collected <see cref="SecurityFlowStepOutcome"/>s
    /// and extracted flow variables. Returning a non-empty string emits a security finding with the
    /// formatted multi-step chain evidence.
    /// </summary>
    /// <param name="invariantDetector">
    /// Asynchronous evaluator receiving the scenario context, collected step outcomes, and shared variable dictionary.
    /// Return a non-empty violation description when an invariant is broken, or <see langword="null"/> when secure.
    /// </param>
    /// <returns>The same <see cref="SecurityScenarioBuilder"/> for chaining.</returns>
    public SecurityScenarioBuilder AssertFlowInvariant(
        Func<SecurityScenarioContext, IReadOnlyList<SecurityFlowStepOutcome>, IReadOnlyDictionary<string, string>, Task<string?>> invariantDetector)
    {
        ArgumentNullException.ThrowIfNull(invariantDetector);

        _steps.Add(new FlowInvariantAssertionStep(invariantDetector));
        return this;
    }

    /// <summary>
    /// Materializes an immutable <see cref="ISecurityAttackScenario"/> from the configured probes and bursts.
    /// </summary>
    /// <returns>The executable <see cref="ISecurityAttackScenario"/>.</returns>
    public ISecurityAttackScenario Build()
    {
        return new BuiltSecurityScenario(
            _name,
            _ruleId,
            _severity,
            _owaspApi,
            _owaspTop10,
            _cweId,
            [.. _steps]);
    }

    private static (MSecuritySeverity Severity, string OwaspApi, string OwaspTop10, string CweId) ResolveDefaultMetadata(string ruleId)
    {
        return ruleId.ToUpperInvariant() switch
        {
            MSecurityRuleIds.MSEC201 => (MSecuritySeverity.High, "API6:2023", "A04:2025", "CWE-362"),
            MSecurityRuleIds.MSEC202 => (MSecuritySeverity.Critical, "API5:2023", "A01:2025", "CWE-269"),
            MSecurityRuleIds.MSEC203 => (MSecuritySeverity.Critical, "API8:2023", "A07:2025", "CWE-345"),
            MSecurityRuleIds.MSEC204 => (MSecuritySeverity.High, "API6:2023", "A04:2025", "CWE-841"),
            MSecurityRuleIds.MSEC205 => (MSecuritySeverity.High, "API4:2023", "A04:2025", "CWE-770"),
            _ => (MSecuritySeverity.High, "API6:2023", "A04:2025", "CWE-840")
        };
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxChars ? value : value[..maxChars] + "...";
    }

    private static string InterpolateTemplate(string template, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(template) || variables.Count == 0 || !template.Contains("{{", StringComparison.Ordinal))
        {
            return template;
        }

        return TemplateVariableRegex.Replace(template, match =>
        {
            string key = match.Groups["name"].Value;
            return variables.TryGetValue(key, out string? value) ? value : match.Value;
        });
    }

    private sealed class FlowExecutionState
    {
        public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<SecurityFlowStepOutcome> Outcomes { get; } = [];

        public bool IsStopped { get; set; }
    }

    private interface IScenarioStep
    {
        Task<(MSecurityFinding? Finding, int ProbesExecuted)> ExecuteAsync(
            BuiltSecurityScenario owner,
            SecurityScenarioContext context,
            FlowExecutionState flowState,
            ILogger logger,
            CancellationToken cancellationToken);
    }

    private sealed class SingleProbeStep(
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string? jsonBody,
        Func<SecurityScenarioContext, HttpResponseMessage, string, Task<string?>>? vulnerabilityDetector) : IScenarioStep
    {
        public async Task<(MSecurityFinding? Finding, int ProbesExecuted)> ExecuteAsync(
            BuiltSecurityScenario owner,
            SecurityScenarioContext context,
            FlowExecutionState flowState,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            _ = flowState;
            using HttpRequestMessage? request = await context
                .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint: null, jsonBody: jsonBody, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (request is null)
            {
                return (null, 0);
            }

            string stepEndpointId = $"{method.Method} {relativeUri}";
            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, stepEndpointId))
            {
                return (null, 0);
            }

            try
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        stepEndpointId,
                        owner.RuleId,
                        persona.ToString(),
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    return (null, 1);
                }

                using HttpResponseMessage response = maybeResponse;

                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                string? evidence;
                if (vulnerabilityDetector is not null)
                {
                    evidence = await vulnerabilityDetector(context, response, body).ConfigureAwait(false);
                }
                else
                {
                    int statusCode = (int)response.StatusCode;
                    evidence = persona != SecurityPersonaDescriptor.AuthorizedOwner && statusCode is >= 200 and <= 299
                        ? $"Persona={persona}; Method={method.Method}; Uri={relativeUri}; Status={statusCode} ({response.StatusCode}); Body={Truncate(body, 240)}"
                        : null;
                }

                if (string.IsNullOrWhiteSpace(evidence))
                {
                    return (null, 1);
                }

                MSecurityFinding finding = owner.CreateFinding(
                    $"{method.Method} {relativeUri}",
                    $"Business-logic scenario '{owner.Name}' detected a vulnerability on {method.Method} {relativeUri} (Persona={persona}).",
                    evidence);

                return (finding, 1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SecurityScenarioBuilder] Probe '{ScenarioName}' failed on {Method} {Uri} for persona {Persona}: {Message}",
                    owner.Name,
                    method.Method,
                    relativeUri,
                    persona,
                    ex.Message);
                return (null, 1);
            }
        }
    }

    private sealed class ConcurrentBurstStep(
        int concurrency,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        Func<int, string?>? jsonBodyFactory,
        Func<SecurityScenarioContext, IReadOnlyList<(int StatusCode, string Body)>, Task<string?>>? vulnerabilityDetector) : IScenarioStep
    {
        public async Task<(MSecurityFinding? Finding, int ProbesExecuted)> ExecuteAsync(
            BuiltSecurityScenario owner,
            SecurityScenarioContext context,
            FlowExecutionState flowState,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            _ = flowState;
            List<HttpRequestMessage> preparedRequests = new(concurrency);
            try
            {
                for (int i = 0; i < concurrency; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? payload = jsonBodyFactory is not null ? jsonBodyFactory(i) : null;
                    HttpRequestMessage? req = await context
                        .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint: null, jsonBody: payload, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    if (req is null)
                    {
                        return (null, 0);
                    }

                    preparedRequests.Add(req);
                }

                TaskCompletionSource launchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource allReadyGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                int readyCount = 0;
                int totalCount = preparedRequests.Count;

                Task<(int StatusCode, string Body)>[] burstTasks = new Task<(int StatusCode, string Body)>[totalCount];
                for (int i = 0; i < totalCount; i++)
                {
                    HttpRequestMessage request = preparedRequests[i];
                    burstTasks[i] = Task.Run(async () =>
                    {
                        if (Interlocked.Increment(ref readyCount) == totalCount)
                        {
                            allReadyGate.TrySetResult();
                        }

                        await launchGate.Task.ConfigureAwait(false);

                        string burstEndpointId = $"{method.Method} {relativeUri}";
                        try
                        {
                            (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                                .SendAsync(
                                    context.Client,
                                    request,
                                    context.HostContext,
                                    burstEndpointId,
                                    owner.RuleId,
                                    persona.ToString(),
                                    timeoutOverride: null,
                                    outerCancellationToken: cancellationToken,
                                    logger: logger)
                                .ConfigureAwait(false);

                            if (timedOut || maybeResponse is null)
                            {
                                return (StatusCodes.Status408RequestTimeout, SecurityEndpointTimeoutGuard.RequestTimedOutReason);
                            }

                            using HttpResponseMessage response = maybeResponse;

                            string body = await response.Content
                                .ReadAsStringAsync(cancellationToken)
                                .ConfigureAwait(false);

                            return ((int)response.StatusCode, body);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "[SecurityScenarioBuilder] Concurrent burst request failed in '{ScenarioName}' on {Method} {Uri}: {Message}",
                                owner.Name,
                                method.Method,
                                relativeUri,
                                ex.Message);
                            return (500, ex.Message);
                        }
                    }, cancellationToken);
                }

                using (CancellationTokenSource readyWaitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    Task timeoutTask = Task.Delay(TimeSpan.FromSeconds(5), readyWaitCts.Token);
                    Task completed = await Task.WhenAny(allReadyGate.Task, timeoutTask).ConfigureAwait(false);
                    if (completed == allReadyGate.Task)
                    {
                        await readyWaitCts.CancelAsync().ConfigureAwait(false);
                    }
                }

                launchGate.TrySetResult();
                (int StatusCode, string Body)[] responses = await Task.WhenAll(burstTasks).ConfigureAwait(false);

                string? evidence;
                if (vulnerabilityDetector is not null)
                {
                    evidence = await vulnerabilityDetector(context, responses).ConfigureAwait(false);
                }
                else
                {
                    int successCount = responses.Count(static r => r.StatusCode is >= 200 and <= 299);
                    evidence = successCount > 1
                        ? $"ConcurrentBurst={totalCount}; Persona={persona}; SuccessCount={successCount}/{totalCount}; StatusCodes=[{string.Join(",", responses.Select(static r => r.StatusCode))}]"
                        : null;
                }

                if (string.IsNullOrWhiteSpace(evidence))
                {
                    return (null, totalCount);
                }

                MSecurityFinding finding = owner.CreateFinding(
                    $"{method.Method} {relativeUri}",
                    $"Concurrent burst scenario '{owner.Name}' ({totalCount} simultaneous requests) detected a race condition or business-logic flaw on {method.Method} {relativeUri}.",
                    evidence);

                return (finding, totalCount);
            }
            finally
            {
                foreach (HttpRequestMessage req in preparedRequests)
                {
                    req.Dispose();
                }
            }
        }
    }

    private sealed class DeclarativeFlowStep(
        string stepName,
        HttpMethod method,
        Func<IReadOnlyDictionary<string, string>, string> relativeUriFactory,
        SecurityPersonaDescriptor persona,
        Func<IReadOnlyDictionary<string, string>, string?>? jsonBodyFactory,
        Action<SecurityFlowStepOutcome, IDictionary<string, string>>? extractVariables,
        Func<SecurityFlowStepOutcome, bool>? continueIf) : IScenarioStep
    {
        public async Task<(MSecurityFinding? Finding, int ProbesExecuted)> ExecuteAsync(
            BuiltSecurityScenario owner,
            SecurityScenarioContext context,
            FlowExecutionState flowState,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            if (flowState.IsStopped)
            {
                return (null, 0);
            }

            string relativeUri = relativeUriFactory(flowState.Variables);
            string? jsonBody = jsonBodyFactory is not null ? jsonBodyFactory(flowState.Variables) : null;

            using HttpRequestMessage? request = await context
                .CreateAuthenticatedRequestAsync(method, relativeUri, persona, endpoint: null, jsonBody: jsonBody, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (request is null)
            {
                flowState.IsStopped = true;
                return (null, 0);
            }

            string flowEndpointId = $"{method.Method} {relativeUri}";
            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, flowEndpointId))
            {
                flowState.IsStopped = true;
                return (null, 0);
            }

            try
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        flowEndpointId,
                        owner.RuleId,
                        persona.ToString(),
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    flowState.IsStopped = true;
                    return (null, 1);
                }

                using HttpResponseMessage response = maybeResponse;

                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                int statusCode = (int)response.StatusCode;
                string? contentType = response.Content.Headers.ContentType?.MediaType;
                bool isSuccess = statusCode is >= 200 and <= 299
                    && !ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(body, out _);

                SecurityFlowStepOutcome outcome = new(
                    stepName,
                    method.Method,
                    relativeUri,
                    persona,
                    jsonBody,
                    statusCode,
                    body,
                    contentType,
                    isSuccess);

                flowState.Outcomes.Add(outcome);

                if (extractVariables is not null)
                {
                    try
                    {
                        extractVariables(outcome, flowState.Variables);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "[SecurityScenarioBuilder] Flow step '{StepName}' variable extractor failed in scenario '{ScenarioName}': {Message}",
                            stepName,
                            owner.Name,
                            ex.Message);
                    }
                }

                if (continueIf is not null && !continueIf(outcome))
                {
                    flowState.IsStopped = true;
                }

                return (null, 1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SecurityScenarioBuilder] Flow step '{StepName}' failed in scenario '{ScenarioName}' on {Method} {Uri} for persona {Persona}: {Message}",
                    stepName,
                    owner.Name,
                    method.Method,
                    relativeUri,
                    persona,
                    ex.Message);

                flowState.Outcomes.Add(new SecurityFlowStepOutcome(
                    stepName,
                    method.Method,
                    relativeUri,
                    persona,
                    jsonBody,
                    StatusCode: 500,
                    ResponseBody: ex.Message,
                    ContentType: null,
                    IsSuccess: false));
                flowState.IsStopped = true;
                return (null, 1);
            }
        }
    }

    private sealed class FlowInvariantAssertionStep(
        Func<SecurityScenarioContext, IReadOnlyList<SecurityFlowStepOutcome>, IReadOnlyDictionary<string, string>, Task<string?>> invariantDetector) : IScenarioStep
    {
        public async Task<(MSecurityFinding? Finding, int ProbesExecuted)> ExecuteAsync(
            BuiltSecurityScenario owner,
            SecurityScenarioContext context,
            FlowExecutionState flowState,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            try
            {
                string? violation = await invariantDetector(
                        context,
                        flowState.Outcomes.AsReadOnly(),
                        flowState.Variables)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(violation))
                {
                    return (null, 0);
                }

                string chainSummary = string.Join(
                    " -> ",
                    flowState.Outcomes.Select(static (o, idx) =>
                        $"{idx + 1}:{o.StepName}({o.Persona} {o.Method} {o.RequestUri} => HTTP {o.StatusCode}, IsSuccess={o.IsSuccess})"));

                string endpointId = flowState.Outcomes.Count > 0
                    ? $"{flowState.Outcomes[^1].Method} {flowState.Outcomes[^1].RequestUri}"
                    : owner.Name;

                string evidence = $"FlowSteps=[{chainSummary}]; InvariantViolation={violation}";
                MSecurityFinding finding = owner.CreateFinding(
                    endpointId,
                    $"Multi-step business-flow scenario '{owner.Name}' violated security invariant after {flowState.Outcomes.Count} step(s).",
                    evidence);

                return (finding, 0);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SecurityScenarioBuilder] Flow invariant evaluator failed in scenario '{ScenarioName}': {Message}",
                    owner.Name,
                    ex.Message);
                return (null, 0);
            }
        }
    }

    private sealed class BuiltSecurityScenario(
        string name,
        string ruleId,
        MSecuritySeverity severity,
        string owaspApi,
        string owaspTop10,
        string cweId,
        IReadOnlyList<IScenarioStep> steps) : ISecurityAttackScenario
    {
        public string Name => name;

        public string RuleId => ruleId;

        public async Task<SecurityScenarioResult> ExecuteAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            ILogger logger = context.HostContext.Services.GetService<ILogger<SecurityScenarioBuilder>>()
                ?? (ILogger)NullLogger<SecurityScenarioBuilder>.Instance;

            List<MSecurityFinding> findings = [];
            FlowExecutionState flowState = new();
            int totalProbes = 0;

            foreach (IScenarioStep step in steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (MSecurityFinding? finding, int stepProbes) = await step
                    .ExecuteAsync(this, context, flowState, logger, cancellationToken)
                    .ConfigureAwait(false);

                totalProbes += stepProbes;
                if (finding is not null)
                {
                    findings.Add(finding);
                }
            }

            return new SecurityScenarioResult
            {
                Findings = findings,
                ProbesExecuted = totalProbes
            };
        }

        internal MSecurityFinding CreateFinding(string endpointId, string message, string evidence)
        {
            return new MSecurityFinding
            {
                RuleId = ruleId,
                Severity = severity,
                OwaspApiCategory = owaspApi,
                OwaspTop10Category = owaspTop10,
                CweId = cweId,
                EndpointId = endpointId,
                LocationType = nameof(SecurityScenarioBuilder),
                LocationMember = name,
                Message = message,
                Evidence = evidence,
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            };
        }
    }
}
