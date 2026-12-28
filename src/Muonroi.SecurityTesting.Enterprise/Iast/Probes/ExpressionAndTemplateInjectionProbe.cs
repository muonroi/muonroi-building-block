using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast.Probes;

/// <summary>
/// Enterprise deep IAST sink probe (<c>MSEC108</c>) that targets expression, template, formula, and rule-evaluation
/// endpoints with a deterministic prime-product arithmetic canary (<c>1337 * 7331 = 9801547</c>) across common
/// template/expression syntaxes to prove server-side template or expression injection (SSTI / EL injection).
/// </summary>
public sealed class ExpressionAndTemplateInjectionProbe : ISecurityIastProbe
{
    private const string ExpectedEvaluatedCanary = "9801547";
    private const int MaxEvidenceBodyLength = 240;

    private static readonly string[] TargetKeywords =
    [
        "expression",
        "expr",
        "formula",
        "template",
        "render",
        "evaluate",
        "eval",
        "script",
        "feel",
        "liquid",
        "razor",
        "handlebars",
        "compile"
    ];

    private static readonly string[] CanaryPayloads =
    [
        "{{1337*7331}}",
        "${1337*7331}",
        "#{1337*7331}",
        "@(1337*7331)",
        "1337*7331"
    ];

    private static readonly string[] FallbackFieldNames =
    [
        "template",
        "expression",
        "formula",
        "script",
        "content",
        "input"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<ExpressionAndTemplateInjectionProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExpressionAndTemplateInjectionProbe"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public ExpressionAndTemplateInjectionProbe(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<ExpressionAndTemplateInjectionProbe>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(ExpressionAndTemplateInjectionProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC108;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (!IsSupportedMethod(endpoint.Transport.HttpMethod))
            {
                continue;
            }

            IReadOnlyList<string> matchingQueryParams = FindMatchingQueryParameters(endpoint);
            IReadOnlyList<string> matchingBodyProps = FindMatchingBodyProperties(endpoint);
            bool routeMatches = BusinessLogicScenarioHelper.RouteMatchesKeywords(
                endpoint.Transport.RouteTemplate,
                TargetKeywords);

            if (!routeMatches && matchingQueryParams.Count == 0 && matchingBodyProps.Count == 0)
            {
                continue;
            }

            HttpMethod httpMethod = ParseHttpMethod(endpoint.Transport.HttpMethod);
            SecurityPersonaDescriptor persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaDescriptor.Anonymous
                : SecurityPersonaDescriptor.AuthorizedOwner;

            IReadOnlyList<string> allStringQueryParams = DiscoverStringQueryParameters(endpoint);
            IReadOnlyList<string> allStringBodyProps = EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint);

            foreach (string payload in CanaryPayloads)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string relativeUri = BuildProbeUri(
                    endpoint,
                    context,
                    cfg,
                    httpMethod,
                    matchingQueryParams,
                    allStringQueryParams,
                    payload);

                string? jsonBody = EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod)
                    ? BuildProbeJsonBody(endpoint, cfg, matchingBodyProps, allStringBodyProps, payload)
                    : null;

                HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                    httpMethod,
                    relativeUri,
                    persona,
                    endpoint,
                    jsonBody,
                    cancellationToken).ConfigureAwait(false);

                if (request is null)
                {
                    break;
                }

                probesExecuted++;
                (int? statusCode, string responseBody) = await SendAndReadBodyAsync(
                    context.Client,
                    context.HostContext,
                    cfg,
                    request,
                    endpoint.EndpointId,
                    persona.ToString(),
                    payload,
                    cancellationToken).ConfigureAwait(false);

                if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
                {
                    break;
                }

                if (responseBody.Contains(ExpectedEvaluatedCanary, StringComparison.Ordinal))
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC108,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A03:2025",
                        CweId = "CWE-94",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName,
                        LocationMember = endpoint.Transport.ActionMethodName,
                        Message = $"Server-Side Template/Expression Injection on '{endpoint.EndpointId}': server evaluated arithmetic canary payload '{payload}' into '{ExpectedEvaluatedCanary}'.",
                        Evidence = $"TargetUri={relativeUri}, StatusCode={statusCode?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}, Payload={payload}, EvaluatedCanary={ExpectedEvaluatedCanary}, ResponseSnippet={Truncate(responseBody)}",
                        IsRuntimeFinding = true
                    });

                    break;
                }
            }
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private async Task<(int? StatusCode, string Body)> SendAndReadBodyAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg,
        HttpRequestMessage request,
        string endpointId,
        string persona,
        string payload,
        CancellationToken cancellationToken)
    {
        try
        {
            using (request)
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        client,
                        request,
                        hostContext,
                        endpointId,
                        MSecurityRuleIds.MSEC108,
                        persona,
                        timeoutOverride: cfg.PerRequestTimeout,
                        outerCancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (timedOut || maybeResponse is null)
                {
                    return (null, string.Empty);
                }

                using HttpResponseMessage response = maybeResponse;
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ((int)response.StatusCode, body);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[ExpressionAndTemplateInjectionProbe] Probe request failed on {EndpointId} with payload '{Payload}': {Message}",
                endpointId,
                payload,
                ex.Message);
            return (null, string.Empty);
        }
    }

    private static string BuildProbeUri(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        HttpMethod httpMethod,
        IReadOnlyList<string> matchingQueryParams,
        IReadOnlyList<string> allStringQueryParams,
        string payload)
    {
        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);

        if (matchingQueryParams.Count > 0)
        {
            foreach (string param in matchingQueryParams)
            {
                overrides[param] = payload;
            }
        }
        else if (httpMethod == HttpMethod.Get)
        {
            if (allStringQueryParams.Count > 0)
            {
                foreach (string param in allStringQueryParams)
                {
                    overrides[param] = payload;
                }
            }
            else
            {
                overrides["template"] = payload;
                overrides["expression"] = payload;
            }
        }

        string? seededId = BusinessLogicScenarioHelper.ResolveSeededEntityId(endpoint, context.SeededEntityIds);
        string effectiveId = !string.IsNullOrWhiteSpace(seededId) ? seededId : "1";

        return EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            cfg,
            targetEntityId: effectiveId,
            tenantRouteOverride: context.TenantAId,
            parameterOverrides: overrides.Count > 0 ? overrides : null);
    }

    private static string BuildProbeJsonBody(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        IReadOnlyList<string> matchingBodyProps,
        IReadOnlyList<string> allStringBodyProps,
        string payload)
    {
        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> targets = matchingBodyProps.Count > 0
            ? matchingBodyProps
            : allStringBodyProps
                .Where(static p =>
                    !string.Equals(p, "tenantId", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(p, "id", StringComparison.OrdinalIgnoreCase))
                .ToList();

        foreach (string prop in targets)
        {
            overrides[prop] = payload;
        }

        JsonObject fallbackObj = new();
        foreach (string field in FallbackFieldNames)
        {
            fallbackObj[field] = payload;
        }

        return BusinessLogicScenarioHelper.BuildDefaultMutatingPayload(
            endpoint,
            cfg,
            overrides.Count > 0 ? overrides : null,
            fallbackObj.ToJsonString());
    }

    private static bool IsSupportedMethod(string? httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase);

    private static HttpMethod ParseHttpMethod(string httpMethod)
    {
        if (string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Get;
        }

        return BusinessLogicScenarioHelper.ParseHttpMethod(httpMethod);
    }

    private static IReadOnlyList<string> DiscoverStringQueryParameters(MApiSecurityEndpointNode endpoint)
    {
        List<string> names = [];
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(param.TypeName) ||
                param.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(param.Name);
            }
        }

        return names;
    }

    private static IReadOnlyList<string> FindMatchingQueryParameters(MApiSecurityEndpointNode endpoint)
    {
        List<string> matched = [];
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IdentifierMatchesKeywords(param.Name, TargetKeywords))
            {
                matched.Add(param.Name);
            }
        }

        return matched;
    }

    private static IReadOnlyList<string> FindMatchingBodyProperties(MApiSecurityEndpointNode endpoint)
    {
        List<string> matched = [];
        foreach (string prop in EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint))
        {
            if (IdentifierMatchesKeywords(prop, TargetKeywords))
            {
                matched.Add(prop);
            }
        }

        return matched;
    }

    internal static bool IdentifierMatchesKeywords(string? identifier, IReadOnlyCollection<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(identifier) || keywords.Count == 0)
        {
            return false;
        }

        foreach (string token in SplitIdentifierTokens(identifier))
        {
            foreach (string keyword in keywords)
            {
                if (string.Equals(token, keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string singular = SingularizeToken(token);
            if (!string.Equals(singular, token, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string keyword in keywords)
                {
                    if (string.Equals(singular, keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> SplitIdentifierTokens(string identifier)
    {
        StringBuilder current = new();
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            if (c is '-' or '_' or '.' or ' ')
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            if (char.IsUpper(c) && current.Length > 0 && char.IsLower(identifier[i - 1]))
            {
                yield return current.ToString();
                current.Clear();
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static string SingularizeToken(string token)
    {
        if (token.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && token.Length > 3)
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith('s') && !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && token.Length > 3)
        {
            return token[..^1];
        }

        return token;
    }

    private static string Truncate(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= MaxEvidenceBodyLength
            ? singleLine
            : singleLine[..MaxEvidenceBodyLength] + "...";
    }
}
