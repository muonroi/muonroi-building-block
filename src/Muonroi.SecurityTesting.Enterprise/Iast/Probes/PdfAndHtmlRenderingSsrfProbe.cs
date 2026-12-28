using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast.Probes;

/// <summary>
/// Enterprise deep IAST sink probe (<c>MSEC110</c>) that injects HTML/SVG SSRF and local-file-inclusion canaries
/// into PDF, HTML, report, certificate, and document rendering endpoints and verifies via <see cref="SsrfHttpSpyStore"/>
/// and response inspection whether server-side rendering fetches internal/metadata resources or local files.
/// </summary>
public sealed class PdfAndHtmlRenderingSsrfProbe : ISecurityIastProbe
{
    internal const string SsrfCanaryMarker = "muonroi-pdf-ssrf";
    internal const string SsrfCanaryUrl = "http://169.254.169.254/latest/meta-data/muonroi-pdf-ssrf";
    internal const string RenderingCanaryPayload =
        "<img src=\"http://169.254.169.254/latest/meta-data/muonroi-pdf-ssrf\"><iframe src=\"file:///etc/passwd\"></iframe>";

    private const int MaxEvidenceBodyLength = 240;

    private static readonly string[] StrongRenderingRouteKeywords =
    [
        "pdf",
        "render",
        "export",
        "report",
        "certificate",
        "print",
        "html"
    ];

    private static readonly string[] DocumentRouteKeywords =
    [
        "document",
        "documents"
    ];

    private static readonly string[] RenderingFieldKeywords =
    [
        "html",
        "template",
        "markup",
        "content",
        "body",
        "svg",
        "url",
        "uri",
        "source",
        "render",
        "pdf",
        "document"
    ];

    private static readonly string[] ResponseLeakSignatures =
    [
        "root:x:0:0",
        "ami-id",
        "instance-id",
        "iam/security-credentials",
        "[extensions]",
        "[fonts]"
    ];

    private readonly SsrfHttpSpyStore _ssrfSpyStore;
    private readonly SecurityProbeCaptureContext _captureContext;
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<PdfAndHtmlRenderingSsrfProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PdfAndHtmlRenderingSsrfProbe"/> class.
    /// </summary>
    /// <param name="ssrfSpyStore">Shared in-memory outbound HTTP SSRF spy store.</param>
    /// <param name="captureContext">Ambient security probe capture coordinator.</param>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public PdfAndHtmlRenderingSsrfProbe(
        SsrfHttpSpyStore ssrfSpyStore,
        SecurityProbeCaptureContext captureContext,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<PdfAndHtmlRenderingSsrfProbe>? logger = null)
    {
        _ssrfSpyStore = SecurityGuard.NotNull(ssrfSpyStore);
        _captureContext = SecurityGuard.NotNull(captureContext);
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(PdfAndHtmlRenderingSsrfProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC110;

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

            bool strongRouteMatch = BusinessLogicScenarioHelper.RouteMatchesKeywords(
                endpoint.Transport.RouteTemplate,
                StrongRenderingRouteKeywords);
            bool documentRouteMatch = !strongRouteMatch && BusinessLogicScenarioHelper.RouteMatchesKeywords(
                endpoint.Transport.RouteTemplate,
                DocumentRouteKeywords);

            if (!strongRouteMatch && !documentRouteMatch)
            {
                continue;
            }

            IReadOnlyList<string> stringQueryParams = DiscoverStringQueryParameters(endpoint);
            IReadOnlyList<string> matchingQueryParams = stringQueryParams
                .Where(static p => ExpressionAndTemplateInjectionProbe.IdentifierMatchesKeywords(p, RenderingFieldKeywords))
                .ToList();

            IReadOnlyList<string> stringBodyProps = EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint);
            IReadOnlyList<string> matchingBodyProps = stringBodyProps
                .Where(static p => ExpressionAndTemplateInjectionProbe.IdentifierMatchesKeywords(p, RenderingFieldKeywords))
                .ToList();

            bool isGet = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);

            if (!AcceptsRenderingInput(endpoint, isGet, documentRouteMatch, stringQueryParams, matchingQueryParams, stringBodyProps, matchingBodyProps))
            {
                continue;
            }

            HttpMethod httpMethod = ParseHttpMethod(endpoint.Transport.HttpMethod);
            bool isPublic = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint);
            SecurityPersonaDescriptor persona = isPublic
                ? SecurityPersonaDescriptor.Anonymous
                : SecurityPersonaDescriptor.AuthorizedOwner;
            SecurityPersonaKind capturePersona = isPublic
                ? SecurityPersonaKind.Anonymous
                : SecurityPersonaKind.AuthorizedOwner;

            string relativeUri = BuildProbeUri(
                endpoint,
                context,
                cfg,
                isGet,
                matchingQueryParams,
                stringQueryParams);

            string? jsonBody = !isGet
                ? BuildProbeJsonBody(endpoint, cfg, matchingBodyProps, stringBodyProps)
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
                continue;
            }

            int hitsBefore = _ssrfSpyStore.RecordedHits.Count;
            int? statusCode;
            string responseBody;

            using (_captureContext.BeginScope(endpoint, capturePersona))
            {
                probesExecuted++;
                (statusCode, responseBody) = await SendAndReadBodyAsync(
                    context.Client,
                    context.HostContext,
                    cfg,
                    request,
                    endpoint.EndpointId,
                    persona.ToString(),
                    cancellationToken).ConfigureAwait(false);
            }

            SsrfSinkHit[] newHits = [.. _ssrfSpyStore.RecordedHits.Skip(hitsBefore)];
            List<SsrfSinkHit> ssrfHits =
            [
                .. newHits.Where(static hit =>
                    hit.TriggeredSsrfRule ||
                    hit.RequestUri.Contains("169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
                    hit.RequestUri.Contains(SsrfCanaryMarker, StringComparison.OrdinalIgnoreCase))
            ];

            string? leakedSignature = FindResponseLeakSignature(responseBody);

            if (ssrfHits.Count > 0 || !string.IsNullOrWhiteSpace(leakedSignature))
            {
                string hitSummary = ssrfHits.Count > 0
                    ? string.Join("; ", ssrfHits.Select(static h => $"{h.Method} {h.RequestUri} ({h.ViolationReason ?? "SSRF canary"})"))
                    : "none";

                string reason = ssrfHits.Count > 0 && !string.IsNullOrWhiteSpace(leakedSignature)
                    ? $"triggered outbound SSRF fetch(es) [{hitSummary}] AND leaked local file/metadata signature '{leakedSignature}'"
                    : ssrfHits.Count > 0
                        ? $"triggered server-side outbound SSRF fetch(es) [{hitSummary}] during document/HTML rendering"
                        : $"leaked local file or cloud metadata signature '{leakedSignature}' in rendered output";

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC110,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API7:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-918",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"PDF/HTML Rendering SSRF or Local File Inclusion on '{endpoint.EndpointId}': renderer {reason}.",
                    Evidence = $"TargetUri={relativeUri}, StatusCode={statusCode?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}, OutboundHits=[{hitSummary}], ResponseLeak={leakedSignature ?? "none"}, ResponseSnippet={Truncate(responseBody)}",
                    IsRuntimeFinding = true
                });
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
                        MSecurityRuleIds.MSEC110,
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
                "[PdfAndHtmlRenderingSsrfProbe] Probe request failed on {EndpointId}: {Message}",
                endpointId,
                ex.Message);
            return (null, string.Empty);
        }
    }

    private static bool AcceptsRenderingInput(
        MApiSecurityEndpointNode endpoint,
        bool isGet,
        bool documentRouteOnly,
        IReadOnlyList<string> stringQueryParams,
        IReadOnlyList<string> matchingQueryParams,
        IReadOnlyList<string> stringBodyProps,
        IReadOnlyList<string> matchingBodyProps)
    {
        if (isGet)
        {
            return documentRouteOnly
                ? matchingQueryParams.Count > 0
                : stringQueryParams.Count > 0;
        }

        if (documentRouteOnly)
        {
            return matchingBodyProps.Count > 0 || matchingQueryParams.Count > 0;
        }

        bool hasDeclaredBody = !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName) ||
            endpoint.ValidationAndStorage.FieldConstraints.Count > 0;

        if (!hasDeclaredBody)
        {
            // Minimal-API POST/PUT rendering endpoint without explicit DTO reflection metadata.
            return true;
        }

        return stringBodyProps.Count > 0 || stringQueryParams.Count > 0;
    }

    private static string BuildProbeUri(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        bool isGet,
        IReadOnlyList<string> matchingQueryParams,
        IReadOnlyList<string> stringQueryParams)
    {
        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> queryTargets = matchingQueryParams.Count > 0
            ? matchingQueryParams
            : (isGet ? stringQueryParams : []);

        foreach (string param in queryTargets)
        {
            overrides[param] = EndpointPayloadSynthesizer.LooksLikeUrlField(param)
                ? SsrfCanaryUrl
                : RenderingCanaryPayload;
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
        IReadOnlyList<string> stringBodyProps)
    {
        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> targets = matchingBodyProps.Count > 0
            ? matchingBodyProps
            : stringBodyProps
                .Where(static p =>
                    !string.Equals(p, "tenantId", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(p, "id", StringComparison.OrdinalIgnoreCase))
                .ToList();

        foreach (string prop in targets)
        {
            overrides[prop] = EndpointPayloadSynthesizer.LooksLikeUrlField(prop)
                ? SsrfCanaryUrl
                : RenderingCanaryPayload;
        }

        JsonObject fallbackObj = new()
        {
            ["html"] = RenderingCanaryPayload,
            ["template"] = RenderingCanaryPayload,
            ["content"] = RenderingCanaryPayload,
            ["markup"] = RenderingCanaryPayload,
            ["url"] = SsrfCanaryUrl
        };

        return BusinessLogicScenarioHelper.BuildDefaultMutatingPayload(
            endpoint,
            cfg,
            overrides.Count > 0 ? overrides : null,
            fallbackObj.ToJsonString());
    }

    private static bool IsSupportedMethod(string? httpMethod) =>
        string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase);

    private static HttpMethod ParseHttpMethod(string httpMethod)
    {
        if (string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Get;
        }

        return string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            ? HttpMethod.Put
            : HttpMethod.Post;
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
                param.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase) ||
                param.TypeName.Contains("Uri", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(param.Name);
            }
        }

        return names;
    }

    private static string? FindResponseLeakSignature(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        foreach (string signature in ResponseLeakSignatures)
        {
            if (responseBody.Contains(signature, StringComparison.OrdinalIgnoreCase))
            {
                return signature;
            }
        }

        return null;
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
