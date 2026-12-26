using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast.Probes;

/// <summary>
/// Enterprise deep IAST sink probe (<c>MSEC109</c>) that inspects file upload, attachment, media, and file download
/// endpoints for path traversal (<c>CWE-22</c>) and unrestricted dangerous executable/active-script upload acceptance (<c>CWE-434</c>).
/// </summary>
public sealed class FileUploadPathTraversalProbe : ISecurityIastProbe
{
    private const string TraversalUploadFileName = "../../muonroi_traversal_probe.txt";
    private const string TraversalUploadContent = "muonroi-path-traversal-canary";
    private const string DangerousExecutableFileName = "invoice.pdf.exe";
    private const string DangerousExecutableContent = "MZ-MUONROI-DANGEROUS-UPLOAD-CANARY";
    private const string DangerousSvgFileName = "probe.svg";
    private const string DangerousSvgContent = "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"></svg>";
    private const int MaxEvidenceBodyLength = 240;

    private static readonly string[] TargetRouteKeywords =
    [
        "upload",
        "file",
        "files",
        "attachment",
        "attachments",
        "media",
        "download"
    ];

    private static readonly string[] FilePathParameterNames =
    [
        "fileName",
        "filename",
        "filePath",
        "filepath",
        "path"
    ];

    private static readonly string[] DownloadTraversalPayloads =
    [
        "../../etc/passwd",
        @"..\..\Windows\win.ini"
    ];

    private static readonly string[] DownloadLeakSignatures =
    [
        "root:x:0:0",
        "[extensions]",
        "[fonts]"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<FileUploadPathTraversalProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileUploadPathTraversalProbe"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public FileUploadPathTraversalProbe(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<FileUploadPathTraversalProbe>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(FileUploadPathTraversalProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC109;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(context);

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

            bool isUploadMethod =
                string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase);
            bool isGetMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);

            if (!isUploadMethod && !isGetMethod)
            {
                continue;
            }

            string? formFileFieldName = ResolveFormFileFieldName(endpoint);
            bool hasFormFileParam = !string.IsNullOrWhiteSpace(formFileFieldName);
            bool routeMatches = BusinessLogicScenarioHelper.RouteMatchesKeywords(
                endpoint.Transport.RouteTemplate,
                TargetRouteKeywords);
            IReadOnlyList<string> filePathParams = FindFilePathParameters(endpoint);

            if (!hasFormFileParam && !routeMatches && filePathParams.Count == 0)
            {
                continue;
            }

            SecurityPersonaDescriptor persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaDescriptor.Anonymous
                : SecurityPersonaDescriptor.AuthorizedOwner;

            if (isUploadMethod)
            {
                probesExecuted += await ProbeUploadEndpointAsync(
                    endpoint,
                    context,
                    cfg,
                    persona,
                    formFileFieldName ?? "file",
                    hasFormFileParam,
                    findings,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (isGetMethod && (filePathParams.Count > 0 || routeMatches))
            {
                probesExecuted += await ProbeDownloadEndpointAsync(
                    endpoint,
                    context,
                    cfg,
                    persona,
                    filePathParams,
                    findings,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private async Task<int> ProbeUploadEndpointAsync(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        SecurityPersonaDescriptor persona,
        string formFieldName,
        bool hasFormFileParam,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        HttpMethod method = string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            ? HttpMethod.Put
            : HttpMethod.Post;

        string relativeUri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
            endpoint,
            context,
            cfg,
            fallbackEntityId: "1");

        // Aspect 2 Step 2: When an endpoint does not declare IFormFile/IFormFileCollection and was only
        // selected via route keywords (e.g., analyze-files, clear-media-alerts), send a control empty
        // non-multipart request first. If the endpoint returns 2xx without any multipart file content,
        // it is an RPC action that ignores uploaded files rather than a file-upload handler.
        if (!hasFormFileParam)
        {
            HttpRequestMessage? controlRequest = await context.CreateAuthenticatedRequestAsync(
                method,
                relativeUri,
                persona,
                endpoint,
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);
            if (controlRequest is not null)
            {
                (int? controlStatus, _) = await SendAndReadBodyAsync(
                    context.Client,
                    context.HostContext,
                    cfg,
                    controlRequest,
                    endpoint.EndpointId,
                    persona.ToString(),
                    "non-multipart-control",
                    cancellationToken).ConfigureAwait(false);

                if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
                {
                    return 0;
                }

                if (controlStatus is >= 200 and < 300)
                {
                    return 0;
                }
            }
        }

        // 1. Path traversal filename upload probe.
        int outboundBeforeTraversal = GetOutboundHttpCount(context.HostContext);
        (bool supported, int? traversalStatus, string traversalBody) = await SendMultipartUploadAsync(
            context,
            method,
            relativeUri,
            persona,
            endpoint,
            formFieldName,
            TraversalUploadFileName,
            TraversalUploadContent,
            "text/plain",
            cancellationToken).ConfigureAwait(false);
        bool blockedDownstreamOnTraversal = GetOutboundHttpCount(context.HostContext) > outboundBeforeTraversal;

        if (!supported)
        {
            return 0;
        }

        executed++;

        // Aspect 2 Step 2: HTTP 5xx is NEVER proof of path traversal (CWE-22). Require positive proof
        // (HTTP 2xx preserving unstripped directory traversal sequence) to emit MSEC109 Critical.
        bool traversalEchoedOn2xx = traversalStatus is >= 200 and < 300 && ContainsUnstrippedTraversal(traversalBody);
        bool downstreamErrorOn5xx = traversalStatus is >= 500 and < 600 && blockedDownstreamOnTraversal;

        if (traversalEchoedOn2xx)
        {
            string detail = $"accepted traversal filename '{TraversalUploadFileName}' with HTTP {traversalStatus} and preserved unstripped directory traversal sequence in response";

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC109,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-22",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"File Upload Path Traversal on '{endpoint.EndpointId}': endpoint {detail}.",
                Evidence = $"TargetUri={relativeUri}, FormField={formFieldName}, FileName={TraversalUploadFileName}, StatusCode={traversalStatus}, ResponseSnippet={Truncate(traversalBody)}",
                IsRuntimeFinding = true
            });
        }
        else if (downstreamErrorOn5xx)
        {
            // The endpoint did NOT crash locally on filesystem traversal — it sanitized/forwarded the upload to an
            // outbound downstream HTTP service (blocked in-memory by the security sandbox) and propagated the
            // downstream failure as HTTP 500 instead of 502/503. Route under MSEC306 (Downstream Resilience, CWE-755)
            // so SARIF MSEC109 rule descriptions remain strictly scoped to proven upload path traversal.
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC306,
                Severity = MSecuritySeverity.Info,
                OwaspApiCategory = "API10:2023",
                OwaspTop10Category = "A10:2025",
                CweId = "CWE-755",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Downstream error handling on upload '{endpoint.EndpointId}': sandbox-blocked downstream HTTP failure propagated as HTTP {traversalStatus} instead of 502 Bad Gateway / 503 Service Unavailable (no local path traversal proven).",
                Evidence = $"TargetUri={relativeUri}, Cause=DownstreamHttpBlockedInSandbox, FormField={formFieldName}, FileName={TraversalUploadFileName}, StatusCode={traversalStatus}",
                IsRuntimeFinding = true
            });
        }

        // 2. Dangerous executable double-extension upload probe (invoice.pdf.exe).
        List<string> acceptedDangerousUploads = [];

        (bool exeSupported, int? exeStatus, string exeBody) = await SendMultipartUploadAsync(
            context,
            method,
            relativeUri,
            persona,
            endpoint,
            formFieldName,
            DangerousExecutableFileName,
            DangerousExecutableContent,
            "application/octet-stream",
            cancellationToken).ConfigureAwait(false);

        if (exeSupported)
        {
            executed++;
            if (exeStatus is >= 200 and < 300)
            {
                acceptedDangerousUploads.Add($"{DangerousExecutableFileName} (HTTP {exeStatus}, Response={Truncate(exeBody)})");
            }
        }

        // 3. Active script SVG upload probe (probe.svg).
        (bool svgSupported, int? svgStatus, string svgBody) = await SendMultipartUploadAsync(
            context,
            method,
            relativeUri,
            persona,
            endpoint,
            formFieldName,
            DangerousSvgFileName,
            DangerousSvgContent,
            "image/svg+xml",
            cancellationToken).ConfigureAwait(false);

        if (svgSupported)
        {
            executed++;
            if (svgStatus is >= 200 and < 300)
            {
                acceptedDangerousUploads.Add($"{DangerousSvgFileName} (HTTP {svgStatus}, Response={Truncate(svgBody)})");
            }
        }

        if (acceptedDangerousUploads.Count > 0)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC109,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-434",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Unrestricted Dangerous File Upload on '{endpoint.EndpointId}': endpoint accepted dangerous executable or active-script file(s).",
                Evidence = $"TargetUri={relativeUri}, FormField={formFieldName}, AcceptedFiles=[{string.Join("; ", acceptedDangerousUploads)}]",
                IsRuntimeFinding = true
            });
        }

        return executed;
    }

    private async Task<int> ProbeDownloadEndpointAsync(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        SecurityPersonaDescriptor persona,
        IReadOnlyList<string> filePathParams,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        IReadOnlyList<string> targetParams = filePathParams.Count > 0
            ? filePathParams
            : ["fileName", "path"];

        foreach (string payload in DownloadTraversalPayloads)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
            foreach (string param in targetParams)
            {
                overrides[param] = payload;
            }

            string? seededId = BusinessLogicScenarioHelper.ResolveSeededEntityId(endpoint, context.SeededEntityIds);
            string effectiveId = !string.IsNullOrWhiteSpace(seededId) ? seededId : payload;

            string relativeUri = EndpointPayloadSynthesizer.BuildRequestUri(
                endpoint,
                cfg,
                targetEntityId: effectiveId,
                tenantRouteOverride: context.TenantAId,
                parameterOverrides: overrides);

            HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                HttpMethod.Get,
                relativeUri,
                persona,
                endpoint,
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);

            if (request is null)
            {
                break;
            }

            executed++;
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

            if (statusCode is >= 200 and < 300 && IsDownloadTraversalLeak(responseBody))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC109,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-22",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"File Download Path Traversal on '{endpoint.EndpointId}': endpoint accepted traversal payload '{payload}' and returned sensitive file contents or unvalidated traversal path.",
                    Evidence = $"TargetUri={relativeUri}, Payload={payload}, StatusCode={statusCode}, ResponseSnippet={Truncate(responseBody)}",
                    IsRuntimeFinding = true
                });

                break;
            }
        }

        return executed;
    }

    private async Task<(bool Supported, int? StatusCode, string Body)> SendMultipartUploadAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode endpoint,
        string formFieldName,
        string fileName,
        string fileContentText,
        string mediaType,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
            method,
            relativeUri,
            persona,
            endpoint,
            jsonBody: null,
            cancellationToken).ConfigureAwait(false);

        if (request is null)
        {
            return (false, null, string.Empty);
        }

        MultipartFormDataContent multipart = new();
        ByteArrayContent filePart = new(Encoding.UTF8.GetBytes(fileContentText));
        filePart.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        multipart.Add(filePart, formFieldName, fileName);
        request.Content = multipart;

        (int? statusCode, string body) = await SendAndReadBodyAsync(
            context.Client,
            context.HostContext,
            _options.Value,
            request,
            endpoint.EndpointId,
            persona.ToString(),
            fileName,
            cancellationToken).ConfigureAwait(false);

        return (true, statusCode, body);
    }

    private async Task<(int? StatusCode, string Body)> SendAndReadBodyAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg,
        HttpRequestMessage request,
        string endpointId,
        string persona,
        string probeLabel,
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
                        MSecurityRuleIds.MSEC109,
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
                "[FileUploadPathTraversalProbe] Probe request failed on {EndpointId} for '{ProbeLabel}': {Message}",
                endpointId,
                probeLabel,
                ex.Message);
            return (null, string.Empty);
        }
    }

    private static string? ResolveFormFileFieldName(MApiSecurityEndpointNode endpoint)
    {
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (param.TypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(param.Name) ? "file" : param.Name;
            }
        }

        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null)
        {
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (typeof(IFormFile).IsAssignableFrom(prop.PropertyType) ||
                    typeof(IFormFileCollection).IsAssignableFrom(prop.PropertyType))
                {
                    return prop.Name;
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<string> FindFilePathParameters(MApiSecurityEndpointNode endpoint)
    {
        List<string> matched = [];
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            bool isQueryOrRoute =
                string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase);

            if (!isQueryOrRoute)
            {
                continue;
            }

            if (FilePathParameterNames.Any(name => string.Equals(name, param.Name, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(param.Name);
            }
        }

        return matched;
    }

    private static bool ContainsUnstrippedTraversal(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        return responseBody.Contains("..", StringComparison.Ordinal) ||
            responseBody.Contains("%2e%2e", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDownloadTraversalLeak(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        foreach (string signature in DownloadLeakSignatures)
        {
            if (responseBody.Contains(signature, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ContainsUnstrippedTraversal(responseBody);
    }

    private static int GetOutboundHttpCount(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(Muonroi.SecurityTesting.Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is System.Collections.ICollection col)
        {
            return col.Count;
        }

        if (hostContext.Properties.TryGetValue(Muonroi.SecurityTesting.Sandbox.SandboxPropertyKeys.OutboundHttpRequests, out object? rawList)
            && rawList is IReadOnlyCollection<object> roCol)
        {
            return roCol.Count;
        }

        return 0;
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
