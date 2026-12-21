using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Probes;

/// <summary>
/// Built-in OSS IAST sink probe (<c>MSEC112</c>) that reflects over ASP.NET Core <see cref="EndpointDataSource"/>
/// to discover mapped SignalR hubs (<c>Microsoft.AspNetCore.SignalR.HubMetadata</c>), verifies authorization
/// metadata, and executes a live anonymous <c>POST &lt;hubRoute&gt;/negotiate?negotiateVersion=1</c> probe.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SignalRHubAuthorizationProbe : ISecurityIastProbe
{
    private const string SignalRHubMetadataFullName = "Microsoft.AspNetCore.SignalR.HubMetadata";

    private readonly ILogger<SignalRHubAuthorizationProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SignalRHubAuthorizationProbe"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SignalRHubAuthorizationProbe(ILogger<SignalRHubAuthorizationProbe>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(SignalRHubAuthorizationProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC112;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<SignalRHubAuthorizationProbe>>()
            ?? (ILogger)NullLogger<SignalRHubAuthorizationProbe>.Instance;

        MuonroiSecurityTestOptions? options = context.HostContext.Services.GetService<MuonroiSecurityTestOptions>();
        List<HubRouteCandidate> hubCandidates = DiscoverMappedHubs(context.HostContext.Services);

        if (hubCandidates.Count == 0)
        {
            return new SecurityIastProbeResult();
        }

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        using HttpClient anonymousClient = context.HostContext.CreateClient();
        anonymousClient.DefaultRequestHeaders.Authorization = null;
        _ = anonymousClient.DefaultRequestHeaders.Remove("Cookie");

        foreach (HubRouteCandidate hub in hubCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (HasPublicEndpointDeclaration(hub))
            {
                continue;
            }

            bool hasStaticAuthGate = HasStaticAuthorizationGate(hub, options);
            string negotiateUrl = BuildNegotiateUrl(hub.BaseRoute);
            probesExecuted++;

            try
            {
                using HttpRequestMessage request = new(HttpMethod.Post, negotiateUrl);
                using HttpResponseMessage response = await anonymousClient
                    .SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    string body = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    bool hasConnectionNegotiation =
                        body.Contains("connectionToken", StringComparison.OrdinalIgnoreCase)
                        || body.Contains("connectionId", StringComparison.OrdinalIgnoreCase);

                    if (!hasStaticAuthGate || hasConnectionNegotiation)
                    {
                        string hubDisplayName = hub.HubType?.Name ?? "SignalRHub";
                        string snippet = body.Length <= 200 ? body : body[..200] + "...";

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC112,
                            Severity = MSecuritySeverity.Critical,
                            OwaspApiCategory = "API2:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-306",
                            EndpointId = $"HUB {hub.BaseRoute}",
                            LocationType = hub.HubType?.FullName ?? nameof(SignalRHubAuthorizationProbe),
                            LocationMember = hubDisplayName,
                            Message = !hasStaticAuthGate
                                ? $"SignalR hub '{hubDisplayName}' mapped at '{hub.BaseRoute}' has no authorization gate and allowed anonymous /negotiate with HTTP 200 OK. Apply [Authorize] or explicit [MPublicEndpoint(\"reason\")]."
                                : $"SignalR hub '{hubDisplayName}' mapped at '{hub.BaseRoute}' returned HTTP 200 OK with a live connectionToken/connectionId to an anonymous /negotiate caller despite auth metadata.",
                            Evidence = $"NegotiateUrl={negotiateUrl}; Status=HTTP 200 (OK); HasStaticAuthGate={hasStaticAuthGate}; HasConnectionNegotiation={hasConnectionNegotiation}; Body={snippet}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SignalRHubAuthorizationProbe] Anonymous negotiate probe failed for hub '{HubRoute}' ({NegotiateUrl}): {Message}",
                    hub.BaseRoute,
                    negotiateUrl,
                    ex.Message);
            }
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private static List<HubRouteCandidate> DiscoverMappedHubs(IServiceProvider serviceProvider)
    {
        IEnumerable<EndpointDataSource> dataSources = serviceProvider.GetServices<EndpointDataSource>();
        Dictionary<string, HubRouteCandidate> byBaseRoute = new(StringComparer.OrdinalIgnoreCase);

        foreach (EndpointDataSource dataSource in dataSources)
        {
            foreach (Endpoint endpoint in dataSource.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                if (!TryExtractHubType(routeEndpoint, out Type? hubType))
                {
                    continue;
                }

                string baseRoute = NormalizeHubBaseRoute(routeEndpoint.RoutePattern.RawText ?? "/");
                if (!byBaseRoute.TryGetValue(baseRoute, out HubRouteCandidate? candidate))
                {
                    candidate = new HubRouteCandidate(baseRoute, hubType);
                    byBaseRoute[baseRoute] = candidate;
                }
                else if (candidate.HubType is null && hubType is not null)
                {
                    candidate.HubType = hubType;
                }

                candidate.Endpoints.Add(routeEndpoint);
            }
        }

        return byBaseRoute.Values
            .OrderBy(static c => c.BaseRoute, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryExtractHubType(RouteEndpoint routeEndpoint, out Type? hubType)
    {
        hubType = null;
        foreach (object metadata in routeEndpoint.Metadata)
        {
            Type metadataType = metadata.GetType();
            if (string.Equals(metadataType.FullName, SignalRHubMetadataFullName, StringComparison.Ordinal))
            {
                PropertyInfo? hubTypeProp = metadataType.GetProperty(
                    "HubType",
                    BindingFlags.Public | BindingFlags.Instance);
                hubType = hubTypeProp?.GetValue(metadata) as Type;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeHubBaseRoute(string rawRoute)
    {
        string normalized = rawRoute.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        if (normalized.Length > 1)
        {
            normalized = normalized.TrimEnd('/');
        }

        const string negotiateSuffix = "/negotiate";
        if (normalized.EndsWith(negotiateSuffix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^negotiateSuffix.Length];
            if (string.IsNullOrEmpty(normalized))
            {
                normalized = "/";
            }
        }

        return normalized;
    }

    private static string BuildNegotiateUrl(string baseRoute)
    {
        string prefix = string.Equals(baseRoute, "/", StringComparison.Ordinal)
            ? string.Empty
            : baseRoute.TrimEnd('/');
        return $"{prefix}/negotiate?negotiateVersion=1";
    }

    private static bool HasPublicEndpointDeclaration(HubRouteCandidate hub)
    {
        if (hub.HubType is not null && HasPublicEndpointAttribute(hub.HubType.GetCustomAttributes(inherit: true)))
        {
            return true;
        }

        foreach (RouteEndpoint endpoint in hub.Endpoints)
        {
            if (HasPublicEndpointAttribute(endpoint.Metadata))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPublicEndpointAttribute(IEnumerable<object> items)
    {
        foreach (object item in items)
        {
            if (item is MPublicEndpointAttribute
                || string.Equals(item.GetType().Name, nameof(MPublicEndpointAttribute), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStaticAuthorizationGate(
        HubRouteCandidate hub,
        MuonroiSecurityTestOptions? options)
    {
        List<object> allMetadata = [];
        if (hub.HubType is not null)
        {
            allMetadata.AddRange(hub.HubType.GetCustomAttributes(inherit: true));
        }

        foreach (RouteEndpoint endpoint in hub.Endpoints)
        {
            allMetadata.AddRange(endpoint.Metadata);
        }

        bool hasAllowAnonymous = allMetadata.Any(static m => m is IAllowAnonymous);
        if (hasAllowAnonymous)
        {
            return false;
        }

        if (allMetadata.Any(static m => m is IAuthorizeData))
        {
            return true;
        }

        if (options is not null)
        {
            if (options.RecognizedAuthAttributeNames.Count > 0)
            {
                foreach (object item in allMetadata)
                {
                    if (MatchesRecognizedAuthName(item.GetType(), options.RecognizedAuthAttributeNames))
                    {
                        return true;
                    }
                }
            }

            if (options.GlobalAuthMiddlewareEnabled)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRecognizedAuthName(Type candidateType, ISet<string> recognizedNames)
    {
        for (Type? current = candidateType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (!string.IsNullOrWhiteSpace(current.FullName) && recognizedNames.Contains(current.FullName))
            {
                return true;
            }

            if (recognizedNames.Contains(current.Name))
            {
                return true;
            }

            if (current.Name.EndsWith("Attribute", StringComparison.Ordinal)
                && current.Name.Length > "Attribute".Length)
            {
                string withoutSuffix = current.Name[..^"Attribute".Length];
                if (recognizedNames.Contains(withoutSuffix))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class HubRouteCandidate(string baseRoute, Type? hubType)
    {
        public string BaseRoute { get; } = baseRoute;

        public Type? HubType { get; set; } = hubType;

        public List<RouteEndpoint> Endpoints { get; } = [];
    }
}
