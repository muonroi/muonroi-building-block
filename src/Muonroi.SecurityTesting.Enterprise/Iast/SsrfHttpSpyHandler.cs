using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable record of an outbound HTTP request intercepted in-memory by <see cref="SsrfHttpSpyHandler"/>.
/// </summary>
/// <param name="Method">Outbound HTTP method.</param>
/// <param name="RequestUri">Target outbound URI.</param>
/// <param name="TriggeredSsrfRule">Whether the URI matched taint, loopback, link-local metadata, or private-network SSRF criteria.</param>
/// <param name="ViolationReason">Diagnostic classification when <paramref name="TriggeredSsrfRule"/> is <see langword="true"/>.</param>
/// <param name="EndpointId">Active endpoint identifier, if any.</param>
/// <param name="ObservedAtUtc">UTC timestamp when intercepted.</param>
public sealed record SsrfSinkHit(
    string Method,
    string RequestUri,
    bool TriggeredSsrfRule,
    string? ViolationReason,
    string? EndpointId,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Thread-safe singleton store aggregating outbound HTTP interceptions across all transient <see cref="SsrfHttpSpyHandler"/> instances.
/// </summary>
public sealed class SsrfHttpSpyStore
{
    private static readonly string[] ExactPrivilegedHeaderNames =
    [
        "Authorization",
        "X-Admin-Key",
        "X-Api-Key",
        "Api-Key",
        "X-Auth-Token",
        "X-Internal-Key",
        "X-Internal-Token",
        "X-Service-Key",
        "X-Secret-Key",
        "X-Master-Key"
    ];

    private static readonly string[] PrivilegedHeaderNameFragments =
    [
        "admin-key",
        "api-key",
        "internal-key",
        "service-key",
        "secret-key",
        "auth-token",
        "access-token"
    ];

    private sealed record VirtualizedHttpHitRecord(string? CorrelationId, string? TraceId);

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly SandboxOutboundHttpSpy? _ossHttpSpy;
    private readonly ILogger? _logger;
    private readonly SecurityTaintMarkerRegistry? _markerRegistry;
    private readonly HashSet<string> _configuredDownstreamAuthorities;
    private readonly ConcurrentQueue<SsrfSinkHit> _hits = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly ConcurrentQueue<SecurityOracleVerificationRecord> _oracleVerifications = new();
    private readonly object _virtualizedHitsSync = new();
    private readonly List<VirtualizedHttpHitRecord> _virtualizedHits = [];

    internal sealed record OutboundClassification(
        Uri? Uri,
        string RawUri,
        string? CorrelationId,
        string? TraceId,
        SecurityProbeCaptureScope? Scope,
        PlantedTaintMarker? PlantedMarker,
        bool IsVulnerable,
        string? Reason,
        MSecuritySeverity Severity,
        bool ShouldVirtualizeSuccess);

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfHttpSpyStore"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="ossHttpSpy">Optional OSS outbound HTTP sandbox spy to mirror intercepted requests into.</param>
    /// <param name="configuration">Optional host configuration used to distinguish static configured downstream service endpoints from user-injected SSRF targets.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    /// <param name="markerRegistry">Optional planted-marker registry for delayed/background sink attribution (Aspect 4 / A4-3 &amp; A4-4).</param>
    public SsrfHttpSpyStore(
        SecurityProbeCaptureContext? captureContext = null,
        SandboxOutboundHttpSpy? ossHttpSpy = null,
        IConfiguration? configuration = null,
        ILogger? logger = null,
        SecurityTaintMarkerRegistry? markerRegistry = null)
    {
        _captureContext = captureContext;
        _ossHttpSpy = ossHttpSpy;
        _logger = logger;
        _markerRegistry = markerRegistry;
        _configuredDownstreamAuthorities = ExtractConfiguredDownstreamAuthorities(configuration);
    }

    internal ILogger? DiagnosticLogger => _logger;

    internal bool IsConfiguredDownstreamAuthority(Uri? uri)
        => uri is not null
            && uri.IsAbsoluteUri
            && _configuredDownstreamAuthorities.Contains(uri.Authority);

    private static string? TryExtractOutboundHeaderValue(HttpRequestMessage request, string headerName)
    {
        if (request.Headers.TryGetValues(headerName, out IEnumerable<string>? values))
        {
            string joined = string.Join(",", values).Trim();
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        return null;
    }

    /// <summary>Gets all outbound HTTP requests intercepted by <see cref="SsrfHttpSpyHandler"/>.</summary>
    public IReadOnlyCollection<SsrfSinkHit> RecordedHits => _hits;

    /// <summary>Gets the current snapshot count of virtualized HTTP hits for probe-scoped delta attribution.</summary>
    internal int GetVirtualizedHttpHitSnapshotCount()
    {
        lock (_virtualizedHitsSync)
        {
            return _virtualizedHits.Count;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> only if a virtualized downstream HTTP hit recorded at or after
    /// <paramref name="hitCountBefore"/> is positively attributed to <paramref name="probeCorrelationId"/>
    /// or <paramref name="probeTraceId"/>. Unattributed background hits return <see langword="false"/>.
    /// </summary>
    internal bool HasVirtualizedHttpHitForProbe(
        int hitCountBefore,
        string? probeCorrelationId,
        string? probeTraceId)
    {
        string? expectedCorr = string.IsNullOrWhiteSpace(probeCorrelationId) ? null : probeCorrelationId.Trim();
        string? expectedTrace = string.IsNullOrWhiteSpace(probeTraceId) ? null : probeTraceId.Trim();

        lock (_virtualizedHitsSync)
        {
            if (_virtualizedHits.Count <= hitCountBefore)
            {
                return false;
            }

            for (int i = Math.Max(0, hitCountBefore); i < _virtualizedHits.Count; i++)
            {
                VirtualizedHttpHitRecord rec = _virtualizedHits[i];
                if (expectedCorr is null && expectedTrace is null)
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(rec.CorrelationId))
                {
                    if (expectedCorr is not null
                        && string.Equals(rec.CorrelationId.Trim(), expectedCorr, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    continue;
                }

                if (expectedTrace is not null
                    && !string.IsNullOrWhiteSpace(rec.TraceId)
                    && string.Equals(rec.TraceId.Trim(), expectedTrace, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Gets all <c>MSEC106</c> SSRF findings detected by <see cref="SsrfHttpSpyHandler"/>.</summary>
    public IReadOnlyCollection<MSecurityFinding> Findings => _findings;

    /// <summary>Gets oracle verification records emitted by the SSRF spy (such as <c>UnattributedSink</c> or <c>BlockedByAppConnectCallback</c>).</summary>
    public IReadOnlyCollection<SecurityOracleVerificationRecord> OracleVerifications => _oracleVerifications;

    /// <summary>
    /// Clears all recorded outbound HTTP hits, findings, and oracle verifications.
    /// </summary>
    public void Reset()
    {
        while (_hits.TryDequeue(out _))
        {
        }

        while (_findings.TryDequeue(out _))
        {
        }

        while (_oracleVerifications.TryDequeue(out _))
        {
        }
    }

    internal OutboundClassification ClassifyOutboundRequest(HttpRequestMessage request)
    {
        SecurityGuard.NotNull(request);

        Uri? uri = request.RequestUri;
        string rawUri = uri?.OriginalString ?? string.Empty;
        string? reqCorrId = TryExtractOutboundHeaderValue(request, "X-Correlation-Id")
            ?? TryExtractOutboundHeaderValue(request, "X-Request-Id")
            ?? SecurityProbeCorrelationContext.CurrentProbeCorrelationId;
        string? reqTraceId = Activity.Current is { TraceId: var tid } && tid != default
            ? tid.ToString()
            : SecurityProbeCorrelationContext.CurrentProbeTraceId;
        SecurityProbeCaptureScope? scope = _captureContext?.ResolveScopeForOutboundCall(reqCorrId, reqTraceId);
        PlantedTaintMarker? plantedMarker = null;
        _markerRegistry?.TryResolveMarkerInText(rawUri, out plantedMarker);

        bool isVulnerable = TryClassifySsrfTarget(uri, rawUri, out string? reason, out MSecuritySeverity severity);
        bool isGrpcOutbound = string.Equals(
            request.Content?.Headers.ContentType?.MediaType,
            "application/grpc",
            StringComparison.OrdinalIgnoreCase);
        bool shouldVirtualizeSuccess = !isVulnerable && !isGrpcOutbound && IsConfiguredDownstreamAuthority(uri);

        return new OutboundClassification(
            Uri: uri,
            RawUri: rawUri,
            CorrelationId: reqCorrId,
            TraceId: reqTraceId,
            Scope: scope,
            PlantedMarker: plantedMarker,
            IsVulnerable: isVulnerable,
            Reason: reason,
            Severity: severity,
            ShouldVirtualizeSuccess: shouldVirtualizeSuccess);
    }

    internal void CommitConnectCallbackBlocked(
        HttpRequestMessage request,
        OutboundClassification classification,
        string blockReason)
    {
        RecordCommonTelemetry(request, classification, shouldVirtualizeSuccess: false);

        string attributedEndpoint = classification.PlantedMarker?.EndpointId
            ?? classification.Scope?.Endpoint.EndpointId
            ?? "outbound-http-sink";

        SsrfSinkHit hit = new(
            Method: request.Method.Method,
            RequestUri: classification.RawUri,
            TriggeredSsrfRule: false,
            ViolationReason: $"BlockedByAppConnectCallback: {blockReason}",
            EndpointId: attributedEndpoint,
            ObservedAtUtc: DateTimeOffset.UtcNow);
        _hits.Enqueue(hit);

        _oracleVerifications.Enqueue(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC106,
            Persona: classification.PlantedMarker?.Persona ?? classification.Scope?.Persona.ToString() ?? "Unknown",
            EndpointId: attributedEndpoint,
            Outcome: "Pass",
            StatusCode: 0,
            Reason: "BlockedByAppConnectCallback",
            Details: $"Outbound {request.Method.Method} {classification.RawUri} blocked by app connect-time filter ({blockReason})."));
    }

    internal bool CommitClassifiedOutboundRequest(
        HttpRequestMessage request,
        OutboundClassification classification,
        string? connectProof = null)
    {
        RecordCommonTelemetry(request, classification, classification.ShouldVirtualizeSuccess);

        string? attributedEndpointId = classification.PlantedMarker?.EndpointId
            ?? classification.Scope?.Endpoint.EndpointId;

        SsrfSinkHit hit = new(
            Method: request.Method.Method,
            RequestUri: classification.RawUri,
            TriggeredSsrfRule: classification.IsVulnerable,
            ViolationReason: classification.Reason,
            EndpointId: attributedEndpointId,
            ObservedAtUtc: DateTimeOffset.UtcNow);
        _hits.Enqueue(hit);

        if (!classification.IsVulnerable)
        {
            return classification.ShouldVirtualizeSuccess;
        }

        // Aspect 4 (A4-4): During a real audit run (_captureContext != null), an outbound sink with NEITHER
        // an active probe scope NOR a matched planted probe marker CANNOT be scored as MSEC106 Critical.
        // Record NotEvaluated: UnattributedSink instead of emitting Critical on "outbound-http-sink".
        if (classification.PlantedMarker is null
            && classification.Scope is null
            && _captureContext is not null)
        {
            _oracleVerifications.Enqueue(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC106,
                Persona: "BackgroundOrUnknown",
                EndpointId: "outbound-http-sink",
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "UnattributedSink",
                Details: $"Outbound {request.Method.Method} {classification.RawUri} ({classification.Reason ?? "ssrf-target"}) could not be mapped to an originating request or planted probe marker."));
            return false;
        }

        Uri? uri = classification.Uri;
        string rawUri = classification.RawUri;
        string? reason = classification.Reason;
        MSecuritySeverity severity = classification.Severity;
        SecurityProbeCaptureScope? scope = classification.Scope;
        PlantedTaintMarker? plantedMarker = classification.PlantedMarker;

        bool inboundAllowAnonymous = scope?.Endpoint.EndpointAuth.HasAllowAnonymous == true;
        string? privilegedHeader = TryFindPrivilegedOutboundHeader(request);
        bool isDotSegmentFinding = reason is not null &&
            (reason.Contains("path traversal", StringComparison.OrdinalIgnoreCase) ||
             reason.Contains("dot-segment", StringComparison.OrdinalIgnoreCase));

        string cweId;
        string messagePrefix;
        if (severity == MSecuritySeverity.Medium && !isDotSegmentFinding && inboundAllowAnonymous && privilegedHeader is not null)
        {
            severity = MSecuritySeverity.High;
            cweId = "CWE-74";
            messagePrefix = $"Unauthenticated Downstream URL Query Injection with Privileged Outbound Header '{privilegedHeader}' (configured host unchanged)";
        }
        else if (isDotSegmentFinding && severity == MSecuritySeverity.Medium)
        {
            cweId = "CWE-22";
            messagePrefix = "Downstream URL Dot-Segment Injection (configured host unchanged, normalized path remained within prefix)";
        }
        else
        {
            cweId = severity switch
            {
                MSecuritySeverity.Medium => "CWE-74",
                MSecuritySeverity.High => "CWE-22",
                _ => "CWE-918"
            };
            messagePrefix = severity switch
            {
                MSecuritySeverity.Medium => "Downstream URL Query Injection (configured host unchanged, full SSRF NOT confirmed)",
                MSecuritySeverity.High => "Downstream URL Path Traversal (configured host unchanged)",
                _ => "Server-Side Request Forgery (SSRF) sink hit"
            };
        }

        string normalizedPath = uri is not null && uri.IsAbsoluteUri ? uri.PathAndQuery : rawUri;
        StringBuilder evidenceBuilder = new();
        evidenceBuilder.Append($"Blocked outbound HTTP {request.Method.Method} {rawUri} ({reason})");
        if (uri is not null && uri.IsAbsoluteUri)
        {
            evidenceBuilder.Append($"; NormalizedPath={normalizedPath}");
        }

        if (plantedMarker is not null)
        {
            bool delayedSink = scope is null
                || !string.Equals(scope.Endpoint.EndpointId, plantedMarker.EndpointId, StringComparison.OrdinalIgnoreCase);
            evidenceBuilder.Append($"; OriginEndpointId={plantedMarker.EndpointId}; OriginField={plantedMarker.FieldPath}; ProbeId={plantedMarker.ProbeId}; DelayedSink={delayedSink}");
            if (!string.IsNullOrWhiteSpace(plantedMarker.SubtypeName))
            {
                evidenceBuilder.Append($"; OriginSubtype={plantedMarker.SubtypeName}");
            }
        }

        if (!string.IsNullOrWhiteSpace(connectProof))
        {
            evidenceBuilder.Append($"; ConnectProof={connectProof}");
        }

        if (inboundAllowAnonymous)
        {
            evidenceBuilder.Append("; InboundAllowAnonymous=True");
        }

        if (privilegedHeader is not null)
        {
            evidenceBuilder.Append($"; OutboundPrivilegedHeader={privilegedHeader}");
        }

        string normalizedMessageSuffix = uri is not null && uri.IsAbsoluteUri
            ? $"; NormalizedPath={normalizedPath}"
            : string.Empty;

        string finalEndpointId = plantedMarker?.EndpointId
            ?? scope?.Endpoint.EndpointId
            ?? "outbound-http-sink";
        string? finalLocationType = plantedMarker?.ControllerTypeName
            ?? scope?.Endpoint.Transport.ControllerTypeName;
        string? finalLocationMember = plantedMarker?.ActionMethodName
            ?? scope?.Endpoint.Transport.ActionMethodName;

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC106,
            Severity = severity,
            OwaspApiCategory = "API7:2023",
            OwaspTop10Category = "A01:2025",
            CweId = cweId,
            EndpointId = finalEndpointId,
            LocationType = finalLocationType,
            LocationMember = finalLocationMember,
            Message = $"{messagePrefix}: outbound {request.Method.Method} request reached '{rawUri}' ({reason}{normalizedMessageSuffix}).",
            Evidence = evidenceBuilder.ToString(),
            IsRuntimeFinding = true
        };

        _findings.Enqueue(finding);
        scope?.RecordFinding(finding);
        return false;
    }

    private void RecordCommonTelemetry(
        HttpRequestMessage request,
        OutboundClassification classification,
        bool shouldVirtualizeSuccess)
    {
        if (shouldVirtualizeSuccess)
        {
            lock (_virtualizedHitsSync)
            {
                _virtualizedHits.Add(new VirtualizedHttpHitRecord(classification.CorrelationId, classification.TraceId));
            }

            classification.Scope?.MarkVirtualHttpDownstreamHit();
        }

        string normalizedOutboundPath = SqlStatementProofOracle.NormalizeDownstreamCallPath(classification.RawUri);
        if (!string.IsNullOrWhiteSpace(normalizedOutboundPath))
        {
            classification.Scope?.RecordDownstreamCall(new DownstreamCallTracePoint(
                NormalizedTargetPath: normalizedOutboundPath,
                TimestampUtc: DateTimeOffset.UtcNow,
                IsVirtualized: shouldVirtualizeSuccess,
                SequenceNumber: SqlStatementSqlParser.NextSequenceNumber()));
        }

        if (classification.Uri is not null)
        {
            _ossHttpSpy?.Record(
                request.Method.Method,
                classification.Uri,
                traceId: classification.TraceId,
                wasBlocked: !shouldVirtualizeSuccess,
                correlationId: classification.CorrelationId);
        }
    }

    /// <summary>
    /// Evaluates and records an outbound <see cref="HttpRequestMessage"/> intercepted on the host under test.
    /// Returns <see langword="true"/> when the request is a non-vulnerable call to a configured downstream
    /// service authority that should receive a virtualized 200 OK response instead of a 403 sandbox block (Z2).
    /// </summary>
    /// <param name="request">The intercepted outbound HTTP request.</param>
    internal bool RecordOutboundRequest(HttpRequestMessage request)
    {
        OutboundClassification classification = ClassifyOutboundRequest(request);
        return CommitClassifiedOutboundRequest(request, classification);
    }

    private static string? TryFindPrivilegedOutboundHeader(HttpRequestMessage request)
    {
        if (request.Headers.Authorization is not null &&
            (!string.IsNullOrWhiteSpace(request.Headers.Authorization.Parameter) ||
             !string.IsNullOrWhiteSpace(request.Headers.Authorization.Scheme)))
        {
            return "Authorization";
        }

        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key))
            {
                continue;
            }

            if (!IsPrivilegedHeaderName(header.Key))
            {
                continue;
            }

            if (header.Value.Any(static v => !string.IsNullOrWhiteSpace(v)))
            {
                return header.Key;
            }
        }

        return null;
    }

    private static bool IsPrivilegedHeaderName(string headerName)
    {
        foreach (string exact in ExactPrivilegedHeaderNames)
        {
            if (string.Equals(headerName, exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string fragment in PrivilegedHeaderNameFragments)
        {
            if (headerName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryClassifySsrfTarget(Uri? uri, string rawUri, out string? reason, out MSecuritySeverity severity)
    {
        severity = MSecuritySeverity.Critical;
        bool hasTaint = rawUri.Contains(DbCommandTaintInterceptor.TaintPrefix, StringComparison.OrdinalIgnoreCase);

        if (uri is null || !uri.IsAbsoluteUri)
        {
            if (hasTaint)
            {
                reason = "URI contains unvalidated user taint canary token";
                return true;
            }

            reason = null;
            return false;
        }

        string host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            reason = null;
            return false;
        }

        if (IsCloudMetadataHost(host))
        {
            reason = "Targets cloud instance metadata service";
            return true;
        }

        // Configured downstream microservice BaseUrls (e.g. LlmApiConfigs:BaseUrl) legitimately receive
        // forwarded parameters when properly encoded via Uri.EscapeDataString.
        // Require EXPLOIT-PROOF evidence on configured downstream authorities and calibrate severity by blast radius:
        //   (1) Unescaped '../' or '..\' dot-segment whose normalized Uri.AbsolutePath escapes a parent route prefix -> High (CWE-22).
        //   (2) Unescaped dot-segment whose normalized path remains inside the original prefix -> Medium (CWE-22).
        //   (3) Delimiter breakout '?__msec_inj=1' into uri.Query on configured host -> Medium (query-parameter injection, host unchanged).
        //   (4) Cross-host / cloud metadata / arbitrary external URL SSRF -> Critical.
        if (_configuredDownstreamAuthorities.Contains(uri.Authority))
        {
            if (hasTaint && ContainsDotSegmentTraversal(rawUri))
            {
                if (DidNormalizedPathEscapePrefix(uri, rawUri))
                {
                    severity = MSecuritySeverity.High;
                    reason = $"Downstream path traversal PROVEN on configured host: normalized outbound path escaped route prefix to '{uri.PathAndQuery}'";
                    return true;
                }

                severity = MSecuritySeverity.Medium;
                reason = $"Unencoded dot-segment reached configured host (normalized path '{uri.PathAndQuery}' remained within prefix)";
                return true;
            }

            if (uri.Query.Contains(SsrfHttpSpyHandler.PathEscapeQueryMarker, StringComparison.OrdinalIgnoreCase)
                || rawUri.Contains("?" + SsrfHttpSpyHandler.PathEscapeQueryMarker, StringComparison.OrdinalIgnoreCase)
                || rawUri.Contains("&" + SsrfHttpSpyHandler.PathEscapeQueryMarker, StringComparison.OrdinalIgnoreCase))
            {
                severity = MSecuritySeverity.Medium;
                reason = "Downstream query injection PROVEN on configured host: unescaped delimiter ('?') broke out of path segment into outbound query string (missing Uri.EscapeDataString)";
                return true;
            }

            reason = null;
            return false;
        }

        if (hasTaint)
        {
            reason = "URI contains unvalidated user taint canary token";
            return true;
        }

        if (uri.IsLoopback ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Targets loopback interface";
            return true;
        }

        if (IPAddress.TryParse(host, out IPAddress? ipAddress) && IsPrivateOrLinkLocalIp(ipAddress))
        {
            reason = $"Targets private or link-local IP address ({ipAddress})";
            return true;
        }

        reason = null;
        return false;
    }

    private static bool ContainsDotSegmentTraversal(string rawUri)
    {
        return rawUri.Contains("/../", StringComparison.Ordinal)
            || rawUri.Contains("/..\\", StringComparison.Ordinal)
            || rawUri.Contains("\\..\\", StringComparison.Ordinal)
            || rawUri.Contains("..\\", StringComparison.Ordinal)
            || rawUri.Contains("/..", StringComparison.Ordinal)
            || rawUri.Contains("%2e%2e/", StringComparison.OrdinalIgnoreCase)
            || rawUri.Contains("%2e%2e%2f", StringComparison.OrdinalIgnoreCase)
            || rawUri.Contains("%2e%2e%5c", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DidNormalizedPathEscapePrefix(Uri uri, string rawUri)
    {
        string rawPath = ExtractRawPath(rawUri);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string[] rawSegments = rawPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        int firstDotDotIndex = -1;
        for (int i = 0; i < rawSegments.Length; i++)
        {
            if (string.Equals(rawSegments[i], "..", StringComparison.Ordinal) ||
                string.Equals(rawSegments[i], "%2e%2e", StringComparison.OrdinalIgnoreCase))
            {
                firstDotDotIndex = i;
                break;
            }
        }

        if (firstDotDotIndex <= 0)
        {
            return false;
        }

        string[] normalizedSegments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int matchedPrefixCount = 0;
        int maxPrefixCompare = Math.Min(firstDotDotIndex, normalizedSegments.Length);
        while (matchedPrefixCount < maxPrefixCompare &&
               string.Equals(rawSegments[matchedPrefixCount], normalizedSegments[matchedPrefixCount], StringComparison.OrdinalIgnoreCase))
        {
            matchedPrefixCount++;
        }

        int droppedPrefixSegments = firstDotDotIndex - matchedPrefixCount;
        if (matchedPrefixCount == 0 &&
            !rawSegments[0].Contains(DbCommandTaintInterceptor.TaintPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return droppedPrefixSegments >= 2;
    }

    private static string ExtractRawPath(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return string.Empty;
        }

        int pathStart = 0;
        int schemeIndex = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            int authorityEnd = rawUri.IndexOfAny(['/', '\\', '?', '#'], schemeIndex + 3);
            if (authorityEnd < 0)
            {
                return string.Empty;
            }

            pathStart = authorityEnd;
        }

        int queryOrFragmentIndex = rawUri.IndexOfAny(['?', '#'], pathStart);
        return queryOrFragmentIndex >= 0
            ? rawUri[pathStart..queryOrFragmentIndex]
            : rawUri[pathStart..];
    }

    private static bool IsHighConfidenceSsrf(string rawUri, Uri? uri)
    {
        if (rawUri.Contains(DbCommandTaintInterceptor.TaintPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return uri is not null && uri.IsAbsoluteUri && IsCloudMetadataHost(uri.DnsSafeHost);
    }

    private static bool IsCloudMetadataHost(string host)
    {
        return string.Equals(host, "169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "100.100.100.200", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, "fd00:ec2::254", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> ExtractConfiguredDownstreamAuthorities(IConfiguration? configuration)
    {
        HashSet<string> authorities = new(StringComparer.OrdinalIgnoreCase);
        if (configuration is null)
        {
            return authorities;
        }

        foreach (KeyValuePair<string, string?> kv in configuration.AsEnumerable())
        {
            if (string.IsNullOrWhiteSpace(kv.Value))
            {
                continue;
            }

            if (Uri.TryCreate(kv.Value.Trim(), UriKind.Absolute, out Uri? parsed)
                && (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                && !IsCloudMetadataHost(parsed.DnsSafeHost))
            {
                authorities.Add(parsed.Authority);
            }
        }

        return authorities;
    }

    private static bool IsPrivateOrLinkLocalIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] octets = ip.GetAddressBytes();
            return octets[0] == 10
                || (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31)
                || (octets[0] == 192 && octets[1] == 168)
                || (octets[0] == 169 && octets[1] == 254)
                || octets[0] == 127
                || octets[0] == 0;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
            {
                return true;
            }

            byte[] bytes = ip.GetAddressBytes();
            // RFC 4193 Unique Local Addresses: fc00::/7
            return (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }
}

/// <summary>
/// Outbound <see cref="DelegatingHandler"/> that blocks all external network connections in-memory during security testing
/// and records <c>MSEC106</c> SSRF findings when tainted, loopback, cloud-metadata, or RFC1918 private URIs are requested.
/// </summary>
public sealed class SsrfHttpSpyHandler : DelegatingHandler
{
    /// <summary>Benign synthetic cloud metadata URI used to test SSRF sinks completely in-memory.</summary>
    public const string CloudMetadataProbeUrl = "http://169.254.169.254/latest/meta-data/";

    /// <summary>Benign synthetic loopback URI used to test SSRF sinks completely in-memory.</summary>
    public const string LoopbackProbeUrl = "http://127.0.0.1:8080/internal";

    /// <summary>Delimiter-escape marker used to cryptographically prove missing <see cref="Uri.EscapeDataString"/> on downstream path interpolation.</summary>
    public const string PathEscapeQueryMarker = "__msec_inj=1";

    private readonly SsrfHttpSpyStore _store;
    private readonly bool _hasAppConnectCallback;

    internal static readonly AsyncLocal<ConnectCallbackCheckState?> CurrentConnectCheckState = new();

    internal sealed class ConnectCallbackCheckState
    {
        public bool HasVerdict { get; private set; }
        public bool WasBlockedByApp { get; private set; }
        public string Reason { get; private set; } = string.Empty;

        public void MarkBlocked(string reason)
        {
            HasVerdict = true;
            WasBlockedByApp = true;
            Reason = reason;
        }

        public void MarkAllowed(string reason)
        {
            HasVerdict = true;
            WasBlockedByApp = false;
            Reason = reason;
        }
    }

    internal sealed class SsrfConnectCheckCompletedException : Exception
    {
        public SsrfConnectCheckCompletedException()
            : base("Muonroi SSRF connect-time verification completed without transmitting HTTP bytes.")
        {
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfHttpSpyHandler"/> class.
    /// </summary>
    /// <param name="store">Optional shared SSRF spy store; creates an isolated store when omitted.</param>
    public SsrfHttpSpyHandler(SsrfHttpSpyStore? store = null)
        : this(store, hasAppConnectCallback: false)
    {
    }

    internal SsrfHttpSpyHandler(SsrfHttpSpyStore? store, bool hasAppConnectCallback)
    {
        _store = store ?? new SsrfHttpSpyStore();
        _hasAppConnectCallback = hasAppConnectCallback;
    }

    /// <summary>Gets all outbound HTTP hits recorded in the underlying <see cref="SsrfHttpSpyStore"/>.</summary>
    public IReadOnlyCollection<SsrfSinkHit> RecordedHits => _store.RecordedHits;

    /// <summary>Gets all <c>MSEC106</c> SSRF findings recorded in the underlying <see cref="SsrfHttpSpyStore"/>.</summary>
    public IReadOnlyCollection<MSecurityFinding> Findings => _store.Findings;

    /// <summary>
    /// Builds a deterministic benign SSRF probe URL carrying both the link-local metadata address and a field taint canary.
    /// </summary>
    /// <param name="fieldName">The input field or parameter name.</param>
    /// <returns>Synthetic probe URL blocked 100% in-memory by <see cref="SsrfHttpSpyHandler"/>.</returns>
    public static string CreateProbeUrl(string fieldName)
    {
        return $"{CloudMetadataProbeUrl}{DbCommandTaintInterceptor.CreateCanary(fieldName)}";
    }

    /// <summary>
    /// Builds a deterministic benign SSRF probe URL carrying a pre-registered per-probe marker token
    /// (<c>__MUONROI_TAINT_{field}_{probeId}__</c>) for delayed/background sink attribution (Aspect 4 / A4-3 &amp; A4-4).
    /// </summary>
    public static string CreateProbeUrlFromToken(string markerToken)
    {
        return $"{CloudMetadataProbeUrl}{markerToken}";
    }

    /// <summary>
    /// Builds a delimiter-breakout probe value carrying a taint canary plus <c>?__msec_inj=1</c>
    /// to prove whether a downstream HTTP client interpolates route inputs without <see cref="Uri.EscapeDataString"/>.
    /// </summary>
    /// <param name="fieldName">The route parameter name.</param>
    /// <returns>Unencoded probe value (URL-encoded on the inbound request so ASP.NET Core binds the raw <c>?</c>).</returns>
    public static string CreatePathEscapeProbeValue(string fieldName)
    {
        return $"{DbCommandTaintInterceptor.CreateCanary(fieldName)}?{PathEscapeQueryMarker}";
    }

    private static readonly ConcurrentDictionary<MethodBase, string> CallerJsonPayloadCache = new();

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        SecurityGuard.NotNull(request);

        SsrfHttpSpyStore.OutboundClassification classification = _store.ClassifyOutboundRequest(request);
        if (!classification.IsVulnerable)
        {
            bool shouldVirtualizeSuccess = _store.CommitClassifiedOutboundRequest(request, classification);
            if (shouldVirtualizeSuccess)
            {
                return BuildVirtualizedSuccessResponse(request, _store.DiagnosticLogger);
            }

            return BuildBlockedResponse(request);
        }

        // Aspect 4 (A4-5): When the named HttpClient configures a SocketsHttpHandler.ConnectCallback
        // (e.g., connect-time IP/SSRF filtering), evaluate whether the app's own ConnectCallback lets
        // the connection proceed before emitting MSEC106 Critical. Our wrapper disposes any opened stream
        // immediately and throws SsrfConnectCheckCompletedException so zero HTTP bytes leave the host.
        if (_hasAppConnectCallback && InnerHandler is not null)
        {
            ConnectCallbackCheckState checkState = new();
            ConnectCallbackCheckState? previousState = CurrentConnectCheckState.Value;
            CurrentConnectCheckState.Value = checkState;
            try
            {
                using HttpResponseMessage _ = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (SsrfConnectCheckCompletedException)
            {
                // Expected sentinel thrown immediately after evaluating the app's ConnectCallback.
            }
            catch (Exception ex) when (checkState.HasVerdict)
            {
                _store.DiagnosticLogger?.Debug(
                    "[SsrfHttpSpyHandler] ConnectCallback verification completed with verdict (Blocked={Blocked}, Reason={Reason}, InnerEx={ExType}).",
                    checkState.WasBlockedByApp,
                    checkState.Reason,
                    ex.GetType().Name);
            }
            catch (Exception ex)
            {
                // App's primary handler rejected the request before reaching ConnectCallback (e.g. scheme/host filter).
                _store.DiagnosticLogger?.Debug(
                    "[SsrfHttpSpyHandler] Primary handler rejected SSRF candidate before ConnectCallback ({ExType}: {Message}).",
                    ex.GetType().Name,
                    ex.Message);
                checkState.MarkBlocked($"PrimaryHandlerRejected({ex.GetType().Name}: {ex.Message})");
            }
            finally
            {
                CurrentConnectCheckState.Value = previousState;
            }

            if (checkState.HasVerdict && checkState.WasBlockedByApp)
            {
                _store.CommitConnectCallbackBlocked(request, classification, checkState.Reason);
                return BuildBlockedResponse(request);
            }

            string connectProof = checkState.HasVerdict ? checkState.Reason : "AppConnectCallbackNotInvoked";
            _ = _store.CommitClassifiedOutboundRequest(request, classification, connectProof: connectProof);
            return BuildBlockedResponse(request);
        }

        _ = _store.CommitClassifiedOutboundRequest(request, classification, connectProof: "NoAppConnectCallbackFilter");
        return BuildBlockedResponse(request);
    }

    private static HttpResponseMessage BuildBlockedResponse(HttpRequestMessage request)
    {
        return new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            RequestMessage = request,
            ReasonPhrase = "Blocked in-memory by Muonroi SsrfHttpSpyHandler",
            Content = new StringContent("{\"blockedBy\":\"Muonroi.SsrfHttpSpyHandler\"}", Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage BuildVirtualizedSuccessResponse(
        HttpRequestMessage request,
        ILogger? logger)
    {
        bool prefersPlainText = request.Headers.Accept.Any(static a =>
            string.Equals(a.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
            && !request.Headers.Accept.Any(static a =>
                string.Equals(a.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.MediaType, "*/*", StringComparison.OrdinalIgnoreCase));

        bool prefersBinary = request.Headers.Accept.Any(static a =>
            a.MediaType is not null
            && (string.Equals(a.MediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
                || a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase)))
            && !request.Headers.Accept.Any(static a =>
                string.Equals(a.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.MediaType, "*/*", StringComparison.OrdinalIgnoreCase));

        HttpContent content;
        if (prefersPlainText)
        {
            content = new StringContent("ok", Encoding.UTF8, "text/plain");
        }
        else if (prefersBinary)
        {
            content = new ByteArrayContent([0x00]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }
        else
        {
            string json = SynthesizeCallerTypedJsonOrEmptyObject(logger);
            content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response = new(HttpStatusCode.OK)
        {
            RequestMessage = request,
            ReasonPhrase = "Virtualized in-memory by Muonroi SsrfHttpSpyHandler",
            Content = content
        };
        response.Headers.TryAddWithoutValidation("X-Muonroi-Downstream-Virtualized", "true");
        return response;
    }

    private static string SynthesizeCallerTypedJsonOrEmptyObject(ILogger? logger)
    {
        try
        {
            StackTrace stackTrace = new(skipFrames: 2, fNeedFileInfo: false);
            StackFrame[]? frames = stackTrace.GetFrames();
            if (frames is null || frames.Length == 0)
            {
                return "{}";
            }

            foreach (StackFrame frame in frames)
            {
                MethodBase? method = frame.GetMethod();
                Type? declaringType = method?.DeclaringType;
                string? typeFullName = declaringType?.FullName;
                if (method is null || declaringType is null || string.IsNullOrWhiteSpace(typeFullName))
                {
                    continue;
                }

                if (IsInfrastructureStackNamespace(typeFullName))
                {
                    continue;
                }

                if (CallerJsonPayloadCache.TryGetValue(method, out string? cached))
                {
                    return cached;
                }

                Type? expectedType = ExtractExpectedReturnType(method, declaringType);
                if (expectedType is null)
                {
                    continue;
                }

                string synthesized = SynthesizeJsonForType(expectedType, depth: 0, visited: new HashSet<Type>());
                CallerJsonPayloadCache.TryAdd(method, synthesized);
                return synthesized;
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[SsrfHttpSpyHandler] Failed reflecting caller return type for virtualized downstream response; falling back to empty JSON object: {Message}",
                ex.Message);
        }

        return "{}";
    }

    private static bool IsInfrastructureStackNamespace(string fullName)
        => fullName.StartsWith("System.", StringComparison.Ordinal)
            || fullName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || (fullName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !fullName.Contains(".Tests.", StringComparison.Ordinal))
            || fullName.StartsWith("Polly.", StringComparison.Ordinal)
            || fullName.StartsWith("Xunit.", StringComparison.Ordinal);

    private static Type? ExtractExpectedReturnType(MethodBase method, Type declaringType)
    {
        Type? candidate = null;

        // Async compiler-generated state machine: inspect <>t__builder (AsyncTaskMethodBuilder<T>).
        if (string.Equals(method.Name, "MoveNext", StringComparison.Ordinal))
        {
            FieldInfo? builderField = declaringType.GetField(
                "<>t__builder",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (builderField is not null && builderField.FieldType.IsGenericType)
            {
                Type[] builderArgs = builderField.FieldType.GetGenericArguments();
                if (builderArgs.Length == 1)
                {
                    candidate = builderArgs[0];
                }
            }
        }
        else if (method is MethodInfo methodInfo)
        {
            candidate = methodInfo.ReturnType;
        }

        return UnwrapDeserializableTargetType(candidate);
    }

    private static Type? UnwrapDeserializableTargetType(Type? rawType)
    {
        if (rawType is null || rawType == typeof(void) || rawType == typeof(Task) || rawType == typeof(ValueTask))
        {
            return null;
        }

        Type current = rawType;
        for (int unwrap = 0; unwrap < 4; unwrap++)
        {
            if (current.IsGenericType)
            {
                Type genericDef = current.GetGenericTypeDefinition();
                if (genericDef == typeof(Task<>)
                    || genericDef == typeof(ValueTask<>)
                    || genericDef == typeof(Nullable<>))
                {
                    current = current.GetGenericArguments()[0];
                    continue;
                }

                string genericDefName = genericDef.FullName ?? string.Empty;
                if (genericDefName.StartsWith("Microsoft.AspNetCore.Mvc.ActionResult`1", StringComparison.Ordinal))
                {
                    current = current.GetGenericArguments()[0];
                    continue;
                }
            }

            break;
        }

        string fullName = current.FullName ?? string.Empty;
        if (current == typeof(object)
            || current == typeof(string)
            || current == typeof(HttpResponseMessage)
            || current == typeof(Stream)
            || current == typeof(byte[])
            || current == typeof(JsonDocument)
            || current == typeof(JsonElement)
            || current == typeof(JsonNode)
            || current == typeof(JsonObject)
            || current == typeof(JsonArray)
            || current.IsInterface && !IsGenericCollectionType(current)
            || current.IsAbstract && !current.IsArray && !IsGenericCollectionType(current)
            || fullName.StartsWith("System.ValueTuple`", StringComparison.Ordinal)
            || fullName.StartsWith("Microsoft.AspNetCore.Mvc.", StringComparison.Ordinal)
            || fullName.StartsWith("Microsoft.AspNetCore.Http.", StringComparison.Ordinal))
        {
            return null;
        }

        return current;
    }

    private static bool IsGenericCollectionType(Type type)
    {
        if (type == typeof(string))
        {
            return false;
        }

        if (type.IsArray)
        {
            return true;
        }

        if (typeof(System.Collections.IDictionary).IsAssignableFrom(type))
        {
            return false;
        }

        if (type.IsGenericType)
        {
            Type def = type.GetGenericTypeDefinition();
            if (def == typeof(Dictionary<,>)
                || def == typeof(IDictionary<,>)
                || def == typeof(IReadOnlyDictionary<,>))
            {
                return false;
            }
        }

        return typeof(System.Collections.IEnumerable).IsAssignableFrom(type);
    }

    private static string SynthesizeJsonForType(Type type, int depth, HashSet<Type> visited)
    {
        Type? nullableUnderlying = Nullable.GetUnderlyingType(type);
        if (nullableUnderlying is not null)
        {
            type = nullableUnderlying;
        }

        if (type == typeof(bool))
        {
            return "true";
        }

        if (type == typeof(int) || type == typeof(long) || type == typeof(short)
            || type == typeof(byte) || type == typeof(uint) || type == typeof(ulong)
            || type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            return "1";
        }

        if (type == typeof(string))
        {
            return "\"ok\"";
        }

        if (type == typeof(Guid))
        {
            return "\"00000000-0000-0000-0000-000000000001\"";
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return "\"2026-01-01T00:00:00Z\"";
        }

        if (type.IsEnum)
        {
            Array values = Enum.GetValues(type);
            if (values.Length > 0)
            {
                object? first = values.GetValue(0);
                if (first is not null)
                {
                    return Convert.ToInt64(first, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                }
            }

            return "0";
        }

        if (IsGenericCollectionType(type))
        {
            return "[]";
        }

        if (typeof(System.Collections.IDictionary).IsAssignableFrom(type)
            || (type.IsGenericType
                && (type.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                    || type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)
                    || type.GetGenericTypeDefinition() == typeof(Dictionary<,>))))
        {
            return "{}";
        }

        if (depth >= 4 || !visited.Add(type))
        {
            return "{}";
        }

        try
        {
            PropertyInfo[] props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            if (props.Length == 0)
            {
                return "{}";
            }

            StringBuilder sb = new();
            sb.Append('{');
            bool firstProp = true;
            foreach (PropertyInfo prop in props)
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                if (prop.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
                {
                    continue;
                }

                JsonPropertyNameAttribute? nameAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
                string jsonKey = !string.IsNullOrWhiteSpace(nameAttr?.Name)
                    ? nameAttr.Name
                    : (char.ToLowerInvariant(prop.Name[0]) + prop.Name[1..]);

                string propValue = SynthesizeJsonForType(prop.PropertyType, depth + 1, visited);
                if (!firstProp)
                {
                    sb.Append(',');
                }

                firstProp = false;
                sb.Append(JsonSerializer.Serialize(jsonKey));
                sb.Append(':');
                sb.Append(propValue);
            }

            sb.Append('}');
            return sb.ToString();
        }
        finally
        {
            visited.Remove(type);
        }
    }
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that automatically appends <see cref="SsrfHttpSpyHandler"/>
/// at the innermost <see cref="DelegatingHandler"/> position (so app-configured handlers run first) and wraps
/// any app-configured <see cref="SocketsHttpHandler.ConnectCallback"/> so connect-time IP/SSRF filters are
/// evaluated before reporting <c>MSEC106</c> (Aspect 4 / A4-5).
/// </summary>
public sealed class SsrfHttpMessageHandlerBuilderFilter(SsrfHttpSpyStore store) : IHttpMessageHandlerBuilderFilter
{
    private readonly SsrfHttpSpyStore _store = SecurityGuard.NotNull(store);

    /// <inheritdoc />
    [SuppressMessage(
        "Muonroi.CodeStandards",
        "MSTD0001",
        Justification = "SocketsHttpHandler.ConnectCallback verification requires throwing HttpRequestException or the internal probe completion sentinel.")]
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        SecurityGuard.NotNull(next);
        return builder =>
        {
            next(builder);

            bool hasAppConnectCallback = false;
            SocketsHttpHandler? socketsHandler = FindInnerSocketsHttpHandler(builder.PrimaryHandler);
            if (socketsHandler?.ConnectCallback is { } appConnectCallback)
            {
                hasAppConnectCallback = true;

                // Ensure the app's ConnectCallback receives the real target DnsEndPoint rather than
                // ProcessOutboundHttpGuard's loopback default proxy; our wrapper guarantees zero HTTP bytes leave.
                if (socketsHandler.Proxy is null)
                {
                    socketsHandler.UseProxy = false;
                }

                socketsHandler.ConnectCallback = async (connCtx, ct) =>
                {
                    if (SsrfHttpSpyHandler.CurrentConnectCheckState.Value is not { } probeState)
                    {
                        throw new HttpRequestException("Blocked in-memory by Muonroi SsrfHttpSpyHandler connect-time guard.");
                    }

                    using ProcessOutboundHttpGuard.ConnectCallbackVerificationScope escapeScope =
                        ProcessOutboundHttpGuard.BeginConnectCallbackVerificationScope();
                    using CancellationTokenSource shortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    shortCts.CancelAfter(TimeSpan.FromMilliseconds(1500));

                    try
                    {
                        Stream stream = await appConnectCallback(connCtx, shortCts.Token).ConfigureAwait(false);
                        try
                        {
                            await stream.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception disposeEx)
                        {
                            _store.DiagnosticLogger?.Debug(
                                "[SsrfHttpMessageHandlerBuilderFilter] Failed disposing verified connect stream: {Message}",
                                disposeEx.Message);
                        }

                        probeState.MarkAllowed("AppConnectCallbackReturnedStream");
                    }
                    catch (OperationCanceledException) when (shortCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        if (escapeScope.SocketConnectAttempted || !ProcessOutboundHttpGuard.IsEscapeMonitorActive)
                        {
                            probeState.MarkAllowed($"AppConnectCallbackAttemptedSocketConnect({escapeScope.LastAttemptedAddress ?? connCtx.DnsEndPoint.Host})");
                        }
                        else
                        {
                            probeState.MarkBlocked("AppConnectCallbackTimedOutBeforeSocketConnect");
                        }
                    }
                    catch (Exception ex)
                    {
                        bool socketConnectError = ex is SocketException sockEx
                            && sockEx.SocketErrorCode is SocketError.TimedOut
                                or SocketError.HostUnreachable
                                or SocketError.NetworkUnreachable
                                or SocketError.ConnectionRefused
                                or SocketError.ConnectionReset;
                        if (escapeScope.SocketConnectAttempted || (!ProcessOutboundHttpGuard.IsEscapeMonitorActive && socketConnectError))
                        {
                            probeState.MarkAllowed($"AppConnectCallbackAttemptedSocketConnect({escapeScope.LastAttemptedAddress ?? connCtx.DnsEndPoint.Host}; {ex.GetType().Name})");
                        }
                        else
                        {
                            probeState.MarkBlocked($"AppConnectCallbackRejectedBeforeConnect({ex.GetType().Name}: {ex.Message})");
                        }
                    }

                    throw new SsrfHttpSpyHandler.SsrfConnectCheckCompletedException();
                };
            }

            // Innermost position: all app-configured DelegatingHandlers (auth, headers, SSRF guards) run FIRST.
            builder.AdditionalHandlers.Add(new SsrfHttpSpyHandler(_store, hasAppConnectCallback));
        };
    }

    private static SocketsHttpHandler? FindInnerSocketsHttpHandler(HttpMessageHandler? handler)
    {
        HttpMessageHandler? current = handler;
        for (int depth = 0; depth < 16 && current is not null; depth++)
        {
            if (current is SocketsHttpHandler sockets)
            {
                return sockets;
            }

            if (current is DelegatingHandler delegating)
            {
                current = delegating.InnerHandler;
                continue;
            }

            break;
        }

        return null;
    }
}
