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
    private readonly HashSet<string> _configuredDownstreamAuthorities;
    private readonly ConcurrentQueue<SsrfSinkHit> _hits = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly object _virtualizedHitsSync = new();
    private readonly List<VirtualizedHttpHitRecord> _virtualizedHits = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfHttpSpyStore"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="ossHttpSpy">Optional OSS outbound HTTP sandbox spy to mirror intercepted requests into.</param>
    /// <param name="configuration">Optional host configuration used to distinguish static configured downstream service endpoints from user-injected SSRF targets.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    public SsrfHttpSpyStore(
        SecurityProbeCaptureContext? captureContext = null,
        SandboxOutboundHttpSpy? ossHttpSpy = null,
        IConfiguration? configuration = null,
        ILogger? logger = null)
    {
        _captureContext = captureContext;
        _ossHttpSpy = ossHttpSpy;
        _logger = logger;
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

    /// <summary>
    /// Clears all recorded outbound HTTP hits and findings.
    /// </summary>
    public void Reset()
    {
        while (_hits.TryDequeue(out _))
        {
        }

        while (_findings.TryDequeue(out _))
        {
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

        bool isVulnerable = TryClassifySsrfTarget(uri, rawUri, out string? reason, out MSecuritySeverity severity);
        bool isGrpcOutbound = string.Equals(
            request.Content?.Headers.ContentType?.MediaType,
            "application/grpc",
            StringComparison.OrdinalIgnoreCase);
        bool shouldVirtualizeSuccess = !isVulnerable && !isGrpcOutbound && IsConfiguredDownstreamAuthority(uri);

        if (shouldVirtualizeSuccess)
        {
            lock (_virtualizedHitsSync)
            {
                _virtualizedHits.Add(new VirtualizedHttpHitRecord(reqCorrId, reqTraceId));
            }

            scope?.MarkVirtualHttpDownstreamHit();
        }

        string normalizedOutboundPath = SqlStatementProofOracle.NormalizeDownstreamCallPath(rawUri);
        if (!string.IsNullOrWhiteSpace(normalizedOutboundPath))
        {
            scope?.RecordDownstreamCall(new DownstreamCallTracePoint(
                NormalizedTargetPath: normalizedOutboundPath,
                TimestampUtc: DateTimeOffset.UtcNow,
                IsVirtualized: shouldVirtualizeSuccess,
                SequenceNumber: SqlStatementSqlParser.NextSequenceNumber()));
        }

        if (uri is not null)
        {
            _ossHttpSpy?.Record(
                request.Method.Method,
                uri,
                traceId: reqTraceId,
                wasBlocked: !shouldVirtualizeSuccess,
                correlationId: reqCorrId);
        }

        SsrfSinkHit hit = new(
            Method: request.Method.Method,
            RequestUri: rawUri,
            TriggeredSsrfRule: isVulnerable,
            ViolationReason: reason,
            EndpointId: scope?.Endpoint.EndpointId,
            ObservedAtUtc: DateTimeOffset.UtcNow);
        _hits.Enqueue(hit);

        if (!isVulnerable)
        {
            return shouldVirtualizeSuccess;
        }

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

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC106,
            Severity = severity,
            OwaspApiCategory = "API7:2023",
            OwaspTop10Category = "A01:2025",
            CweId = cweId,
            EndpointId = scope?.Endpoint.EndpointId ?? "outbound-http-sink",
            LocationType = scope?.Endpoint.Transport.ControllerTypeName,
            LocationMember = scope?.Endpoint.Transport.ActionMethodName,
            Message = $"{messagePrefix}: outbound {request.Method.Method} request reached '{rawUri}' ({reason}{normalizedMessageSuffix}).",
            Evidence = evidenceBuilder.ToString(),
            IsRuntimeFinding = true
        };

        _findings.Enqueue(finding);
        scope?.RecordFinding(finding);
        return false;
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

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfHttpSpyHandler"/> class.
    /// </summary>
    /// <param name="store">Optional shared SSRF spy store; creates an isolated store when omitted.</param>
    public SsrfHttpSpyHandler(SsrfHttpSpyStore? store = null)
    {
        _store = store ?? new SsrfHttpSpyStore();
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
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        SecurityGuard.NotNull(request);
        bool shouldVirtualizeSuccess = _store.RecordOutboundRequest(request);
        if (shouldVirtualizeSuccess)
        {
            return Task.FromResult(BuildVirtualizedSuccessResponse(request, _store.DiagnosticLogger));
        }

        HttpResponseMessage blockedResponse = new(HttpStatusCode.Forbidden)
        {
            RequestMessage = request,
            ReasonPhrase = "Blocked in-memory by Muonroi SsrfHttpSpyHandler",
            Content = new StringContent("{\"blockedBy\":\"Muonroi.SsrfHttpSpyHandler\"}", Encoding.UTF8, "application/json")
        };

        return Task.FromResult(blockedResponse);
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
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that automatically prepends <see cref="SsrfHttpSpyHandler"/>
/// to every <see cref="HttpClient"/> created via <see cref="IHttpClientFactory"/> on the server under test.
/// </summary>
public sealed class SsrfHttpMessageHandlerBuilderFilter(SsrfHttpSpyStore store) : IHttpMessageHandlerBuilderFilter
{
    private readonly SsrfHttpSpyStore _store = SecurityGuard.NotNull(store);

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        SecurityGuard.NotNull(next);
        return builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, new SsrfHttpSpyHandler(_store));
        };
    }
}
