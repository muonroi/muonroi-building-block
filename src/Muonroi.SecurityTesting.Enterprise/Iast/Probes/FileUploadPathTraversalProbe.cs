using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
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
    private const string ControlNonExistentFileName = "muonroi_control_nonexistent_probe_file.txt";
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
        "path",
        "file",
        "name",
        "relativePath",
        "virtualPath",
        "subPath",
        "documentPath",
        "folder",
        "directory",
        "dir",
        "key",
        "template"
    ];

    private static readonly string[] OsDownloadTraversalPayloads =
    [
        "../../etc/passwd",
        "../../../../etc/passwd",
        @"..\..\Windows\win.ini",
        @"..\..\..\..\Windows\win.ini"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<FileUploadPathTraversalProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileUploadPathTraversalProbe"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public FileUploadPathTraversalProbe(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<FileUploadPathTraversalProbe>? logger = null)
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
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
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
            IReadOnlyList<string> filePathParams = FindBoundStringFilePathParameters(endpoint, routeMatches);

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
                    oracleVerifications,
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
                    oracleVerifications,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            OracleVerifications = oracleVerifications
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
        List<SecurityOracleVerificationRecord> oracleVerifications,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        HttpMethod method = string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            ? HttpMethod.Put
            : HttpMethod.Post;

        string relativeUri = BusinessLogicScenarioHelper.BuildReusedOrSynthesizedRequestUri(
            endpoint,
            context,
            cfg,
            parameterOverrides: null,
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
                ProbeHttpResponse controlResp = await SendAndReadResponseAsync(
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

                if (controlResp.StatusCode is >= 200 and < 300
                    && !await IsAuthChallengeOrLoginPageRefusalAsync(context, relativeUri, controlResp, cancellationToken).ConfigureAwait(false)
                    && !IsStructuredErrorEnvelopeRefusal(controlResp.TextBody, out _))
                {
                    return 0;
                }
            }
        }

        // 1. Path traversal filename upload probe.
        int outboundBeforeTraversal = GetOutboundHttpCount(context.HostContext);
        (bool supported, ProbeHttpResponse traversalResp) = await SendMultipartUploadAsync(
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

        // Aspect 4 (A4-1 & DR-7): A 3xx redirect to login/challenge, a 200 HTML login page after following
        // an authentication redirect, or a 200 structured error envelope (e.g. {"isSuccess":false}) is a refusal
        // — NEVER an accepted upload (MSEC109).
        if (await IsAuthChallengeOrLoginPageRefusalAsync(context, relativeUri, traversalResp, cancellationToken).ConfigureAwait(false))
        {
            return executed;
        }

        string? traversalEnvelopeReason = null;
        bool traversalRejectedByEnvelope = traversalResp.StatusCode is >= 200 and < 300
            && IsStructuredErrorEnvelopeRefusal(traversalResp.TextBody, out traversalEnvelopeReason);
        if (traversalRejectedByEnvelope)
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC109,
                Persona: persona.ToString(),
                EndpointId: endpoint.EndpointId,
                Outcome: "Pass",
                StatusCode: traversalResp.StatusCode ?? 200,
                Reason: "RejectedByStructuredErrorEnvelope",
                Details: $"FileName={TraversalUploadFileName}; Envelope={traversalEnvelopeReason ?? "isSuccess=false"}"));
        }

        // Aspect 2 Step 2: HTTP 5xx is NEVER proof of path traversal (CWE-22). Require positive proof
        // (HTTP 2xx non-error textual response preserving unstripped directory traversal sequence) to emit MSEC109 Critical.
        bool traversalEchoedOn2xx = traversalResp.StatusCode is >= 200 and < 300
            && !traversalRejectedByEnvelope
            && IsTextualMediaType(traversalResp.MediaType)
            && ContainsUnstrippedTraversal(traversalResp.TextBody);
        bool downstreamErrorOn5xx = traversalResp.StatusCode is >= 500 and < 600 && blockedDownstreamOnTraversal;

        if (traversalEchoedOn2xx)
        {
            string detail = $"accepted traversal filename '{TraversalUploadFileName}' with HTTP {traversalResp.StatusCode} and preserved unstripped directory traversal sequence in response";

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
                Evidence = $"TargetUri={relativeUri}, FormField={formFieldName}, FileName={TraversalUploadFileName}, StatusCode={traversalResp.StatusCode}, ResponseSnippet={Truncate(traversalResp.TextBody)}",
                IsRuntimeFinding = true
            });
        }
        else if (downstreamErrorOn5xx)
        {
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
                Message = $"Downstream error handling on upload '{endpoint.EndpointId}': sandbox-blocked downstream HTTP failure propagated as HTTP {traversalResp.StatusCode} instead of 502 Bad Gateway / 503 Service Unavailable (no local path traversal proven).",
                Evidence = $"TargetUri={relativeUri}, Cause=DownstreamHttpBlockedInSandbox, FormField={formFieldName}, FileName={TraversalUploadFileName}, StatusCode={traversalResp.StatusCode}",
                IsRuntimeFinding = true
            });
        }

        // 2. Dangerous executable double-extension upload probe (invoice.pdf.exe).
        List<string> acceptedDangerousUploads = [];
        DbCommandTaintInterceptor? dbInterceptor = context.HostContext.Services.GetService<DbCommandTaintInterceptor>();
        bool hostUsesDb = dbInterceptor?.HasObservedAnySqlCommands == true;

        int sqlBeforeExe = dbInterceptor?.SqlStatements.Count ?? 0;
        (bool exeSupported, ProbeHttpResponse exeResp) = await SendMultipartUploadAsync(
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
            if (exeResp.StatusCode is >= 200 and < 300
                && !await IsAuthChallengeOrLoginPageRefusalAsync(context, relativeUri, exeResp, cancellationToken).ConfigureAwait(false))
            {
                if (IsStructuredErrorEnvelopeRefusal(exeResp.TextBody, out string? exeEnvelopeReason))
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC109,
                        Persona: persona.ToString(),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: exeResp.StatusCode.Value,
                        Reason: "RejectedByStructuredErrorEnvelope",
                        Details: $"FileName={DangerousExecutableFileName}; Envelope={exeEnvelopeReason ?? "isSuccess=false"}"));
                }
                else if (HasUploadStorageProof(exeResp, dbInterceptor, sqlBeforeExe, hostUsesDb))
                {
                    acceptedDangerousUploads.Add($"{DangerousExecutableFileName} (HTTP {exeResp.StatusCode}, Response={Truncate(exeResp.TextBody)})");
                }
                else
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC109,
                        Persona: persona.ToString(),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: exeResp.StatusCode.Value,
                        Reason: "NoUploadStorageProof",
                        Details: $"FileName={DangerousExecutableFileName}; Status={exeResp.StatusCode}; No DB write or stored file reference observed."));
                }
            }
        }

        // 3. Active script SVG upload probe (probe.svg).
        int sqlBeforeSvg = dbInterceptor?.SqlStatements.Count ?? 0;
        (bool svgSupported, ProbeHttpResponse svgResp) = await SendMultipartUploadAsync(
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
            if (svgResp.StatusCode is >= 200 and < 300
                && !await IsAuthChallengeOrLoginPageRefusalAsync(context, relativeUri, svgResp, cancellationToken).ConfigureAwait(false))
            {
                if (IsStructuredErrorEnvelopeRefusal(svgResp.TextBody, out string? svgEnvelopeReason))
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC109,
                        Persona: persona.ToString(),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: svgResp.StatusCode.Value,
                        Reason: "RejectedByStructuredErrorEnvelope",
                        Details: $"FileName={DangerousSvgFileName}; Envelope={svgEnvelopeReason ?? "isSuccess=false"}"));
                }
                else if (HasUploadStorageProof(svgResp, dbInterceptor, sqlBeforeSvg, hostUsesDb))
                {
                    acceptedDangerousUploads.Add($"{DangerousSvgFileName} (HTTP {svgResp.StatusCode}, Response={Truncate(svgResp.TextBody)})");
                }
                else
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC109,
                        Persona: persona.ToString(),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: svgResp.StatusCode.Value,
                        Reason: "NoUploadStorageProof",
                        Details: $"FileName={DangerousSvgFileName}; Status={svgResp.StatusCode}; No DB write or stored file reference observed."));
                }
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
        IReadOnlyList<string> boundFilePathParams,
        List<MSecurityFinding> findings,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        CancellationToken cancellationToken)
    {
        // GAP 117-1 (P0 proof requirement (a)): A download path-traversal Critical requires that the traversal
        // payload actually binds to a declared string action parameter (Route or Query). NEVER inject undeclared
        // ?fileName=...&path=... query strings onto an int-id-only action such as DownloadInline(int id).
        if (boundFilePathParams.Count == 0)
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC109,
                Persona: persona.ToString(),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "TraversalPayloadNotBound",
                Details: $"Endpoint '{endpoint.EndpointId}' declares no string file/path Route or Query parameter; refusing to inject undeclared query parameters."));
            return 0;
        }

        int executed = 0;
        string? seededId = BusinessLogicScenarioHelper.ResolveSeededEntityId(endpoint, context.SeededEntityIds);

        // GAP 117-1 (P0 proof requirement (b)): Send a clean control request without any traversal payload first
        // so we can prove that any 2xx traversal response genuinely differs from the baseline control response.
        Dictionary<string, string> controlOverrides = new(StringComparer.OrdinalIgnoreCase);
        foreach (string param in boundFilePathParams)
        {
            controlOverrides[param] = ControlNonExistentFileName;
        }

        string controlUri = BusinessLogicScenarioHelper.BuildReusedOrSynthesizedRequestUri(
            endpoint,
            context,
            cfg,
            parameterOverrides: controlOverrides,
            fallbackEntityId: !string.IsNullOrWhiteSpace(seededId) ? seededId : ControlNonExistentFileName);

        ProbeHttpResponse controlResp = default;
        HttpRequestMessage? controlReq = await context.CreateAuthenticatedRequestAsync(
            HttpMethod.Get,
            controlUri,
            persona,
            endpoint,
            jsonBody: null,
            cancellationToken).ConfigureAwait(false);
        if (controlReq is null)
        {
            return 0;
        }

        executed++;
        controlResp = await SendAndReadResponseAsync(
            context.Client,
            context.HostContext,
            cfg,
            controlReq,
            endpoint.EndpointId,
            persona.ToString(),
            "download-control",
            cancellationToken).ConfigureAwait(false);

        if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
        {
            return executed;
        }

        // GAP 117-1 (P0 proof requirement (c)): Plant a scanner-owned temporary canary file outside the
        // allowed root directory so we can prove arbitrary file read with a unique scanner-owned marker,
        // in addition to checking strict OS target file content signatures.
        using PlantedTraversalCanary? plantedCanary = TryPlantTraversalCanary(context.HostContext.Services, _logger);
        List<(string Payload, string? ExpectedCanaryMarker)> candidatePayloads = BuildDownloadTraversalPayloads(
            plantedCanary,
            context.HostContext.Services,
            _logger);

        bool sawAny2xxEqualToControl = false;
        int lastObservedStatus = controlResp.StatusCode ?? 0;

        foreach ((string payload, string? expectedCanaryMarker) in candidatePayloads)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
            foreach (string param in boundFilePathParams)
            {
                overrides[param] = payload;
            }

            string effectiveId = !string.IsNullOrWhiteSpace(seededId) ? seededId : payload;
            string relativeUri = BusinessLogicScenarioHelper.BuildReusedOrSynthesizedRequestUri(
                endpoint,
                context,
                cfg,
                parameterOverrides: overrides,
                fallbackEntityId: effectiveId);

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
            ProbeHttpResponse probeResp = await SendAndReadResponseAsync(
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

            if (probeResp.StatusCode.HasValue)
            {
                lastObservedStatus = probeResp.StatusCode.Value;
            }

            if (probeResp.StatusCode is not (>= 200 and < 300))
            {
                continue;
            }

            // Proof check (b): If the 2xx traversal response is byte-identical to the clean control response,
            // the endpoint ignored the traversal payload (e.g., always returning a static/default resource).
            if (controlResp.StatusCode is >= 200 and < 300
                && !string.IsNullOrEmpty(controlResp.BodySha256)
                && string.Equals(probeResp.BodySha256, controlResp.BodySha256, StringComparison.Ordinal))
            {
                sawAny2xxEqualToControl = true;
                continue;
            }

            // Proof check (c): Require concrete target file content proof (scanner-planted canary marker OR
            // strict OS file content signature). Mere ".." bytes in binary/text responses are NEVER proof.
            if (TryMatchProvenDownloadFileLeak(probeResp.TextBody, expectedCanaryMarker, out string matchedMarkerKind))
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
                    Message = $"File Download Path Traversal on '{endpoint.EndpointId}': bound parameter(s) [{string.Join(", ", boundFilePathParams)}] accepted traversal payload '{payload}' and returned target file contents ({matchedMarkerKind}).",
                    Evidence = $"TargetUri={relativeUri}; BoundParams=[{string.Join(",", boundFilePathParams)}]; Payload={payload}; StatusCode={probeResp.StatusCode}; ControlStatus={controlResp.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}; DiffersFromControl=True; ProofMarker={matchedMarkerKind}; ResponseSnippet={Truncate(probeResp.TextBody)}",
                    IsRuntimeFinding = true
                });

                return executed;
            }
        }

        string notEvalReason = sawAny2xxEqualToControl ? "ResponseEqualsControl" : "NoTargetFileMarkerObserved";
        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC109,
            Persona: persona.ToString(),
            EndpointId: endpoint.EndpointId,
            Outcome: "NotEvaluated",
            StatusCode: lastObservedStatus,
            Reason: notEvalReason,
            Details: $"BoundParams=[{string.Join(",", boundFilePathParams)}]; ControlStatus={controlResp.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}; ControlBodySha256={controlResp.BodySha256 ?? "none"}; Saw2xxEqualToControl={sawAny2xxEqualToControl}"));

        return executed;
    }

    private async Task<(bool Supported, ProbeHttpResponse Response)> SendMultipartUploadAsync(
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
            return (false, default);
        }

        MultipartFormDataContent multipart = new();

        // Aspect 4 (A4-6): Reuse non-file sibling form fields from the successful owner baseline body
        // so upload endpoints with required companion fields do not fail 400 validation.
        JsonObject? baselineFormObj = BusinessLogicScenarioHelper.TryGetOwnerBaselineJsonObject(endpoint, context);
        if (baselineFormObj is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in baselineFormObj)
            {
                if (kvp.Value is null || string.Equals(kvp.Key, formFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kvp.Value is JsonValue scalarVal)
                {
                    string valText = scalarVal.TryGetValue(out string? s)
                        ? s
                        : scalarVal.ToJsonString().Trim('"');
                    multipart.Add(new StringContent(valText, Encoding.UTF8), kvp.Key);
                }
            }
        }

        ByteArrayContent filePart = new(Encoding.UTF8.GetBytes(fileContentText));
        filePart.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        multipart.Add(filePart, formFieldName, fileName);
        request.Content = multipart;

        ProbeHttpResponse response = await SendAndReadResponseAsync(
            context.Client,
            context.HostContext,
            _options.Value,
            request,
            endpoint.EndpointId,
            persona.ToString(),
            fileName,
            cancellationToken).ConfigureAwait(false);

        return (true, response);
    }

    private async Task<ProbeHttpResponse> SendAndReadResponseAsync(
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
                    return default;
                }

                using HttpResponseMessage response = maybeResponse;
                byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                string? locationHeader = response.Headers.Location?.OriginalString;
                if (string.IsNullOrWhiteSpace(locationHeader)
                    && response.Headers.TryGetValues("Location", out IEnumerable<string>? locValues))
                {
                    locationHeader = locValues.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
                }

                string sha256 = Convert.ToHexString(SHA256.HashData(rawBytes));
                string textBody = rawBytes.Length > 0 ? Encoding.UTF8.GetString(rawBytes) : string.Empty;
                return new ProbeHttpResponse((int)response.StatusCode, textBody, sha256, mediaType, locationHeader, response.RequestMessage?.RequestUri);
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
            return default;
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

    private static IReadOnlyList<string> FindBoundStringFilePathParameters(
        MApiSecurityEndpointNode endpoint,
        bool routeMatchesDownloadKeyword)
    {
        List<string> matched = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            bool isQueryOrRoute =
                string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase);

            if (!isQueryOrRoute || string.IsNullOrWhiteSpace(param.Name))
            {
                continue;
            }

            // Only string parameters can accept a traversal path; numeric/GUID IDs (e.g. int id, Guid fileId) cannot.
            if (!IsStringParameterType(param.TypeName))
            {
                continue;
            }

            bool nameMatchesFilePath = FilePathParameterNames.Any(name =>
                string.Equals(name, param.Name, StringComparison.OrdinalIgnoreCase)
                || param.Name.EndsWith("Path", StringComparison.OrdinalIgnoreCase)
                || param.Name.EndsWith("FileName", StringComparison.OrdinalIgnoreCase)
                || param.Name.EndsWith("File", StringComparison.OrdinalIgnoreCase));

            bool isCatchAllOrStringRouteOnDownload = routeMatchesDownloadKeyword
                && string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(param.Name, "id", StringComparison.OrdinalIgnoreCase)
                && !param.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase);

            if ((nameMatchesFilePath || isCatchAllOrStringRouteOnDownload) && seen.Add(param.Name))
            {
                matched.Add(param.Name);
            }
        }

        return matched;
    }

    private static bool IsStringParameterType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        string trimmed = typeName.Trim();
        return string.Equals(trimmed, "string", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "System.String", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextualMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return true;
        }

        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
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

    private static bool TryMatchProvenDownloadFileLeak(
        string responseBody,
        string? expectedCanaryMarker,
        out string matchedMarkerKind)
    {
        matchedMarkerKind = string.Empty;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedCanaryMarker)
            && responseBody.Contains(expectedCanaryMarker, StringComparison.Ordinal))
        {
            matchedMarkerKind = $"PlantedCanary:{expectedCanaryMarker}";
            return true;
        }

        if (responseBody.Contains("root:x:0:0:", StringComparison.Ordinal))
        {
            matchedMarkerKind = "OsMarker:/etc/passwd(root:x:0:0:)";
            return true;
        }

        if (responseBody.Contains("[extensions]", StringComparison.OrdinalIgnoreCase)
            && responseBody.Contains("[fonts]", StringComparison.OrdinalIgnoreCase))
        {
            matchedMarkerKind = "OsMarker:win.ini([extensions]+[fonts])";
            return true;
        }

        return false;
    }

    private static PlantedTraversalCanary? TryPlantTraversalCanary(
        IServiceProvider hostServices,
        ILogger<FileUploadPathTraversalProbe>? logger)
    {
        string token = Guid.NewGuid().ToString("N")[..12];
        string fileName = $"muonroi_msec109_canary_{token}.txt";
        string marker = $"MUONROI_MSEC109_CANARY_{token}";

        List<string> candidateDirs = [];
        try
        {
            IWebHostEnvironment? env = hostServices.GetService<IWebHostEnvironment>();
            if (!string.IsNullOrWhiteSpace(env?.ContentRootPath))
            {
                DirectoryInfo? parent = Directory.GetParent(env.ContentRootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (parent is not null && parent.Exists)
                {
                    candidateDirs.Add(parent.FullName);
                }
            }

            if (!string.IsNullOrWhiteSpace(env?.WebRootPath))
            {
                DirectoryInfo? webParent = Directory.GetParent(env.WebRootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (webParent is not null && webParent.Exists && !candidateDirs.Contains(webParent.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    candidateDirs.Add(webParent.FullName);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[FileUploadPathTraversalProbe] Could not inspect IWebHostEnvironment roots for traversal canary placement: {Message}",
                ex.Message);
        }

        candidateDirs.Add(Path.GetTempPath());

        foreach (string dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            string fullPath = Path.Combine(dir, fileName);
            try
            {
                File.WriteAllText(fullPath, marker, Encoding.UTF8);
                return new PlantedTraversalCanary(fullPath, fileName, marker, logger);
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[FileUploadPathTraversalProbe] Could not plant traversal canary at '{Path}': {Message}",
                    fullPath,
                    ex.Message);
            }
        }

        return null;
    }

    private static List<(string Payload, string? ExpectedCanaryMarker)> BuildDownloadTraversalPayloads(
        PlantedTraversalCanary? canary,
        IServiceProvider hostServices,
        ILogger<FileUploadPathTraversalProbe>? logger)
    {
        List<(string Payload, string? ExpectedCanaryMarker)> payloads = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddPayload(string payload, string? marker)
        {
            if (!string.IsNullOrWhiteSpace(payload) && seen.Add(payload))
            {
                payloads.Add((payload, marker));
            }
        }

        if (canary is not null)
        {
            AddPayload($"../{canary.FileName}", canary.Marker);
            AddPayload($"../../{canary.FileName}", canary.Marker);
            AddPayload($"../../../{canary.FileName}", canary.Marker);

            try
            {
                IWebHostEnvironment? env = hostServices.GetService<IWebHostEnvironment>();
                string[] roots = [env?.WebRootPath ?? string.Empty, env?.ContentRootPath ?? string.Empty];
                foreach (string root in roots)
                {
                    if (string.IsNullOrWhiteSpace(root))
                    {
                        continue;
                    }

                    string rel = Path.GetRelativePath(root, canary.FullPath).Replace('\\', '/');
                    if (rel.Contains("..", StringComparison.Ordinal))
                    {
                        AddPayload(rel, canary.Marker);
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[FileUploadPathTraversalProbe] Could not compute relative traversal path to canary '{Path}': {Message}",
                    canary.FullPath,
                    ex.Message);
            }
        }

        foreach (string osPayload in OsDownloadTraversalPayloads)
        {
            AddPayload(osPayload, null);
        }

        return payloads;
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

    private bool IsStructuredErrorEnvelopeRefusal(string? responseBody, out string? summary)
    {
        summary = null;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        return StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(responseBody, out summary, _logger);
    }

    private static bool HasUploadStorageProof(
        ProbeHttpResponse resp,
        DbCommandTaintInterceptor? dbInterceptor,
        int sqlStatementsBefore,
        bool hostUsesDb)
    {
        // HTTP 201 Created is an explicit server storage contract.
        if (resp.StatusCode == 201)
        {
            return true;
        }

        // Any executed SQL write statement during the upload proves persistence in the app store.
        if (dbInterceptor is not null)
        {
            IReadOnlyList<SqlStatementEvidenceRecord> stmts = dbInterceptor.SqlStatements;
            for (int i = sqlStatementsBefore; i < stmts.Count; i++)
            {
                string op = stmts[i].Operation;
                if (string.Equals(op, "INSERT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(op, "UPDATE", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(op, "MERGE", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(op, "REPLACE", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // For apps without a DB (e.g., filesystem/blob upload services), require non-empty response or 204/200 ack.
        if (!hostUsesDb)
        {
            return true;
        }

        // On DB-backed apps with zero SQL writes during upload, accept only if the response returns a
        // concrete stored file/asset reference (id, url, path, fileName, hash, uploaded=true, saved=true).
        if (!string.IsNullOrWhiteSpace(resp.TextBody))
        {
            string body = resp.TextBody;
            if (body.Contains("\"url\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"fileUrl\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"path\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"filePath\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"fileName\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"fileId\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"assetId\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"mediaId\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"uploaded\":true", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"saved\":true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> IsAuthChallengeOrLoginPageRefusalAsync(
        SecurityScenarioContext context,
        string requestedUri,
        ProbeHttpResponse resp,
        CancellationToken cancellationToken)
    {
        if (!resp.StatusCode.HasValue)
        {
            return false;
        }

        AuthRedirectRefusalResult refusal = await AuthRedirectRefusalDetector
            .EvaluateResponsePartsAsync(
                context.Client,
                context.HostContext,
                context.Graph,
                resp.StatusCode.Value,
                resp.LocationHeader,
                requestedUri,
                resp.FinalRequestUri,
                resp.MediaType,
                resp.TextBody,
                _logger,
                cancellationToken)
            .ConfigureAwait(false);
        return refusal.IsRefused;
    }

    private readonly record struct ProbeHttpResponse(
        int? StatusCode,
        string TextBody,
        string? BodySha256,
        string? MediaType,
        string? LocationHeader = null,
        Uri? FinalRequestUri = null);

    private sealed class PlantedTraversalCanary(
        string fullPath,
        string fileName,
        string marker,
        ILogger<FileUploadPathTraversalProbe>? logger) : IDisposable
    {
        public string FullPath { get; } = fullPath;
        public string FileName { get; } = fileName;
        public string Marker { get; } = marker;

        public void Dispose()
        {
            try
            {
                if (File.Exists(FullPath))
                {
                    File.Delete(FullPath);
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[FileUploadPathTraversalProbe] Failed deleting temporary traversal canary '{Path}': {Message}",
                    FullPath,
                    ex.Message);
            }
        }
    }
}
