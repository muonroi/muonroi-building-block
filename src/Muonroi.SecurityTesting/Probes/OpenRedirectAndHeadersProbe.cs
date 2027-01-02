using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Probes;

/// <summary>
/// Built-in OSS IAST sink probe (<c>MSEC113</c>) that detects external Open Redirect vulnerabilities
/// (<c>CWE-601</c>) on <c>GET</c> endpoints accepting redirect query parameters and optionally verifies
/// strict security response headers (<c>CWE-693</c>) when enabled.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class OpenRedirectAndHeadersProbe : ISecurityIastProbe
{
    private const string EvilRedirectHost = "evil.muonroi.invalid";

    private static readonly (string PayloadKind, string EncodedValue)[] OpenRedirectPayloads =
    [
        ("AbsoluteExternalUrl", "https%3A%2F%2Fevil.muonroi.invalid%2Fphish"),
        ("ProtocolRelativeUrl", "%2F%2Fevil.muonroi.invalid%2Fphish")
    ];

    private static readonly HashSet<string> RedirectParameterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "returnUrl",
        "redirect",
        "redirectUrl",
        "redirectUri",
        "next",
        "continue",
        "goto",
        "target",
        "callbackUrl"
    };

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private readonly bool _enforceStrictHeaders;
    private readonly ILogger<OpenRedirectAndHeadersProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenRedirectAndHeadersProbe"/> class.
    /// </summary>
    /// <param name="enforceStrictHeaders">
    /// When <see langword="true"/>, checks the first non-404 <c>GET</c> response for
    /// <c>X-Content-Type-Options: nosniff</c> and <c>X-Frame-Options</c> / <c>Content-Security-Policy</c> (<c>frame-ancestors</c>).
    /// </param>
    /// <param name="logger">Optional structured logger.</param>
    public OpenRedirectAndHeadersProbe(
        bool enforceStrictHeaders = false,
        ILogger<OpenRedirectAndHeadersProbe>? logger = null)
    {
        _enforceStrictHeaders = enforceStrictHeaders;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(OpenRedirectAndHeadersProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC113;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<OpenRedirectAndHeadersProbe>>()
            ?? (ILogger)NullLogger<OpenRedirectAndHeadersProbe>.Instance;

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        probesExecuted += await ProbeOpenRedirectsAsync(
                context,
                findings,
                logger,
                cancellationToken)
            .ConfigureAwait(false);

        if (_enforceStrictHeaders)
        {
            probesExecuted += await ProbeStrictSecurityHeadersAsync(
                    context,
                    findings,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private async Task<int> ProbeOpenRedirectsAsync(
        SecurityScenarioContext context,
        List<MSecurityFinding> findings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            List<MApiParameterDescriptor> redirectParams = endpoint.Transport.Parameters
                .Where(static p =>
                    string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase)
                    && RedirectParameterNames.Contains(p.Name))
                .ToList();

            if (redirectParams.Count == 0)
            {
                continue;
            }

            string baseUrl = BuildProbeUrl(endpoint);

            foreach (MApiParameterDescriptor param in redirectParams)
            {
                foreach ((string payloadKind, string encodedValue) in OpenRedirectPayloads)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string separator = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                    string probeUrl = $"{baseUrl}{separator}{Uri.EscapeDataString(param.Name)}={encodedValue}";
                    probesExecuted++;

                    try
                    {
                        using HttpRequestMessage request = await CreateGetProbeRequestAsync(
                                context,
                                probeUrl,
                                endpoint,
                                cancellationToken)
                            .ConfigureAwait(false);

                        (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                            .SendAsync(
                                context.Client,
                                request,
                                context.HostContext,
                                endpoint.EndpointId,
                                MSecurityRuleIds.MSEC113,
                                "Anonymous",
                                timeoutOverride: null,
                                outerCancellationToken: cancellationToken,
                                logger: logger)
                            .ConfigureAwait(false);

                        if (timedOut || maybeResponse is null)
                        {
                            break;
                        }

                        using HttpResponseMessage response = maybeResponse;

                        if (TryDetectExternalRedirect(response, out string redirectTarget))
                        {
                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC113,
                                Severity = MSecuritySeverity.High,
                                OwaspApiCategory = "API8:2023",
                                OwaspTop10Category = "A05:2025",
                                CweId = "CWE-601",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(OpenRedirectAndHeadersProbe),
                                LocationMember = endpoint.Transport.ActionMethodName ?? param.Name,
                                Message = $"Endpoint '{endpoint.EndpointId}' is vulnerable to Open Redirect via query parameter '{param.Name}' (redirected to external host '{EvilRedirectHost}'). Validate redirect targets with Url.IsLocalUrl() or a strict allowlist.",
                                Evidence = $"ProbeKind={payloadKind}; Parameter={param.Name}; ProbeUrl={probeUrl}; Status=HTTP {(int)response.StatusCode} ({response.StatusCode}); RedirectTarget={redirectTarget}",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });

                            break;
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
                            "[OpenRedirectAndHeadersProbe] Open redirect probe ({PayloadKind}) failed for {EndpointId} ({ProbeUrl}): {Message}",
                            payloadKind,
                            endpoint.EndpointId,
                            probeUrl,
                            ex.Message);
                    }
                }
            }
        }

        return probesExecuted;
    }

    private async Task<int> ProbeStrictSecurityHeadersAsync(
        SecurityScenarioContext context,
        List<MSecurityFinding> findings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            string probeUrl = BuildProbeUrl(endpoint);
            probesExecuted++;

            try
            {
                using HttpRequestMessage request = await CreateGetProbeRequestAsync(
                        context,
                        probeUrl,
                        endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);

                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC113,
                        "Anonymous",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    continue;
                }

                using HttpResponseMessage response = maybeResponse;

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    continue;
                }

                List<string> missingHeaders = [];

                if (!HasNoSniffHeader(response))
                {
                    missingHeaders.Add("X-Content-Type-Options: nosniff");
                }

                if (!HasFramingProtectionHeader(response))
                {
                    missingHeaders.Add("X-Frame-Options or Content-Security-Policy (frame-ancestors)");
                }

                if (missingHeaders.Count > 0)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC113,
                        Severity = MSecuritySeverity.Medium,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A05:2025",
                        CweId = "CWE-693",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(OpenRedirectAndHeadersProbe),
                        LocationMember = endpoint.Transport.ActionMethodName ?? "SecurityHeaders",
                        Message = $"Endpoint '{endpoint.EndpointId}' omitted strict security response header(s): {string.Join(", ", missingHeaders)}.",
                        Evidence = $"ProbeKind=StrictSecurityHeaders; ProbeUrl={probeUrl}; Status=HTTP {(int)response.StatusCode} ({response.StatusCode}); MissingHeaders=[{string.Join("; ", missingHeaders)}]",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }

                // Evaluate the first non-404 GET response only.
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[OpenRedirectAndHeadersProbe] Strict security header probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                    endpoint.EndpointId,
                    probeUrl,
                    ex.Message);
            }
        }

        return probesExecuted;
    }

    private static async Task<HttpRequestMessage> CreateGetProbeRequestAsync(
        SecurityScenarioContext context,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context
            .CreateAuthenticatedRequestAsync(
                HttpMethod.Get,
                probeUrl,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                jsonBody: null,
                cancellationToken)
            .ConfigureAwait(false);

        return request ?? new HttpRequestMessage(HttpMethod.Get, probeUrl);
    }

    internal static bool TryDetectExternalRedirect(HttpResponseMessage response, out string redirectTarget)
    {
        redirectTarget = string.Empty;

        int statusCode = (int)response.StatusCode;
        if (statusCode is 301 or 302 or 303 or 307 or 308)
        {
            Uri? location = response.Headers.Location;
            if (location is not null && IsEvilLocationUri(location))
            {
                redirectTarget = location.OriginalString;
                return true;
            }

            if (response.Headers.TryGetValues("Location", out IEnumerable<string>? rawValues))
            {
                foreach (string rawLocation in rawValues)
                {
                    if (IsEvilLocationString(rawLocation))
                    {
                        redirectTarget = rawLocation;
                        return true;
                    }
                }
            }
        }

        Uri? finalRequestUri = response.RequestMessage?.RequestUri;
        if (finalRequestUri is { IsAbsoluteUri: true }
            && string.Equals(finalRequestUri.Host, EvilRedirectHost, StringComparison.OrdinalIgnoreCase))
        {
            redirectTarget = finalRequestUri.ToString();
            return true;
        }

        return false;
    }

    private static bool IsEvilLocationUri(Uri location)
    {
        if (location.IsAbsoluteUri
            && string.Equals(location.Host, EvilRedirectHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsEvilLocationString(location.OriginalString);
    }

    private static bool IsEvilLocationString(string? rawLocation)
    {
        if (string.IsNullOrWhiteSpace(rawLocation))
        {
            return false;
        }

        string trimmed = rawLocation.Trim();
        return trimmed.StartsWith($"https://{EvilRedirectHost}", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith($"http://{EvilRedirectHost}", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith($"//{EvilRedirectHost}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasNoSniffHeader(HttpResponseMessage response)
    {
        if (!TryGetHeaderValues(response, "X-Content-Type-Options", out IEnumerable<string> values))
        {
            return false;
        }

        return values.Any(static v => string.Equals(v.Trim(), "nosniff", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasFramingProtectionHeader(HttpResponseMessage response)
    {
        if (TryGetHeaderValues(response, "X-Frame-Options", out IEnumerable<string> xfoValues)
            && xfoValues.Any(static v => !string.IsNullOrWhiteSpace(v)))
        {
            return true;
        }

        if (TryGetHeaderValues(response, "Content-Security-Policy", out IEnumerable<string> cspValues)
            && cspValues.Any(static v => v.Contains("frame-ancestors", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool TryGetHeaderValues(
        HttpResponseMessage response,
        string headerName,
        out IEnumerable<string> values)
    {
        if (response.Headers.TryGetValues(headerName, out IEnumerable<string>? responseValues))
        {
            values = responseValues;
            return true;
        }

        if (response.Content.Headers.TryGetValues(headerName, out IEnumerable<string>? contentValues))
        {
            values = contentValues;
            return true;
        }

        values = [];
        return false;
    }

    private static string BuildProbeUrl(MApiSecurityEndpointNode endpoint)
    {
        Dictionary<string, string> routeParamTypes = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First().TypeName, StringComparer.OrdinalIgnoreCase);

        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return Guid.NewGuid().ToString("D");
            }

            if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
            {
                return "true";
            }

            if (constraint.Contains("alpha", StringComparison.OrdinalIgnoreCase))
            {
                return "sample";
            }

            return "1";
        });
    }
}
