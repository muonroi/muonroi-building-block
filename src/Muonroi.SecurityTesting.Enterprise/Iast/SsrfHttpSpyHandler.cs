using Muonroi.SecurityTesting.Sandbox;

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

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly SandboxOutboundHttpSpy? _ossHttpSpy;
    private readonly HashSet<string> _configuredDownstreamAuthorities;
    private readonly ConcurrentQueue<SsrfSinkHit> _hits = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfHttpSpyStore"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="ossHttpSpy">Optional OSS outbound HTTP sandbox spy to mirror intercepted requests into.</param>
    /// <param name="configuration">Optional host configuration used to distinguish static configured downstream service endpoints from user-injected SSRF targets.</param>
    public SsrfHttpSpyStore(
        SecurityProbeCaptureContext? captureContext = null,
        SandboxOutboundHttpSpy? ossHttpSpy = null,
        IConfiguration? configuration = null)
    {
        _captureContext = captureContext;
        _ossHttpSpy = ossHttpSpy;
        _configuredDownstreamAuthorities = ExtractConfiguredDownstreamAuthorities(configuration);
    }

    /// <summary>Gets all outbound HTTP requests intercepted by <see cref="SsrfHttpSpyHandler"/>.</summary>
    public IReadOnlyCollection<SsrfSinkHit> RecordedHits => _hits;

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
    /// </summary>
    /// <param name="request">The intercepted outbound HTTP request.</param>
    internal void RecordOutboundRequest(HttpRequestMessage request)
    {
        MGuard.NotNull(request);

        Uri? uri = request.RequestUri;
        if (uri is not null)
        {
            _ossHttpSpy?.Record(request.Method.Method, uri);
        }

        string rawUri = uri?.OriginalString ?? string.Empty;
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;

        bool isVulnerable = TryClassifySsrfTarget(uri, rawUri, out string? reason, out MSecuritySeverity severity);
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
            return;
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

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(request);
        _store.RecordOutboundRequest(request);

        HttpResponseMessage blockedResponse = new(HttpStatusCode.Forbidden)
        {
            RequestMessage = request,
            ReasonPhrase = "Blocked in-memory by Muonroi SsrfHttpSpyHandler",
            Content = new StringContent("{\"blockedBy\":\"Muonroi.SsrfHttpSpyHandler\"}", Encoding.UTF8, "application/json")
        };

        return Task.FromResult(blockedResponse);
    }
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that automatically prepends <see cref="SsrfHttpSpyHandler"/>
/// to every <see cref="HttpClient"/> created via <see cref="IHttpClientFactory"/> on the server under test.
/// </summary>
public sealed class SsrfHttpMessageHandlerBuilderFilter(SsrfHttpSpyStore store) : IHttpMessageHandlerBuilderFilter
{
    private readonly SsrfHttpSpyStore _store = MGuard.NotNull(store);

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        MGuard.NotNull(next);
        return builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, new SsrfHttpSpyHandler(_store));
        };
    }
}
