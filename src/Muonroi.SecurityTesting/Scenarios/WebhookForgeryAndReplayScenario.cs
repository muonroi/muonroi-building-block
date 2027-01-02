using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Scenarios;

/// <summary>
/// Built-in OSS business-logic security pack (<c>MSEC203</c>) that detects webhook and callback <c>POST</c> endpoints
/// and probes them with unsigned payloads, forged HMAC signature headers, and stale replay timestamps.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class WebhookForgeryAndReplayScenario : ISecurityAttackScenario
{
    private const string ForgedSha256Signature = "sha256=0000000000000000000000000000000000000000000000000000000000000000";
    private const string ForgedSha1Signature = "sha1=0000000000000000000000000000000000000000";
    private const string UnsignedProbePayload = "{\"event\":\"security.probe\",\"id\":\"evt_probe_1\"}";
    private const string ForgedProbePayload = "{\"event\":\"security.probe\",\"id\":\"evt_probe_2\"}";

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SignatureHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Signature",
        "X-Hub-Signature",
        "X-Hub-Signature-256",
        "Stripe-Signature",
        "X-Webhook-Signature",
        "X-Signature-256"
    };

    private readonly ILogger<WebhookForgeryAndReplayScenario>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookForgeryAndReplayScenario"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public WebhookForgeryAndReplayScenario(ILogger<WebhookForgeryAndReplayScenario>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "WebhookForgeryAndReplayPack";

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC203;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<WebhookForgeryAndReplayScenario>>()
            ?? (ILogger)NullLogger<WebhookForgeryAndReplayScenario>.Instance;

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (!IsWebhookCandidate(endpoint))
            {
                continue;
            }

            string probeUrl = BuildProbeUrl(endpoint);
            List<string> acceptedVectors = [];

            // (a) Unsigned POST JSON probe
            probesExecuted++;
            (bool unsignedAccepted, string unsignedSummary) = await SendWebhookProbeAsync(
                    context.Client,
                    context.HostContext,
                    probeUrl,
                    UnsignedProbePayload,
                    headers: null,
                    "Unsigned",
                    endpoint.EndpointId,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (unsignedAccepted)
            {
                acceptedVectors.Add(unsignedSummary);
            }

            // (b) Forged HMAC signature header probe
            probesExecuted++;
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Dictionary<string, string> forgedHeaders = new(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Signature"] = ForgedSha256Signature,
                ["X-Hub-Signature-256"] = ForgedSha256Signature,
                ["X-Hub-Signature"] = ForgedSha1Signature,
                ["Stripe-Signature"] = $"t={nowUnix},v1=0000000000000000000000000000000000000000000000000000000000000000"
            };

            (bool forgedAccepted, string forgedSummary) = await SendWebhookProbeAsync(
                    context.Client,
                    context.HostContext,
                    probeUrl,
                    ForgedProbePayload,
                    forgedHeaders,
                    "ForgedHmac",
                    endpoint.EndpointId,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (forgedAccepted)
            {
                acceptedVectors.Add(forgedSummary);
            }

            // (c) Stale replay timestamp probe (2 hours ago)
            probesExecuted++;
            long staleUnix = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
            string replayPayload = $"{{\"event\":\"security.probe\",\"id\":\"evt_probe_3\",\"timestamp\":{staleUnix}}}";
            Dictionary<string, string> staleReplayHeaders = new(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Timestamp"] = staleUnix.ToString(CultureInfo.InvariantCulture),
                ["X-Webhook-Timestamp"] = staleUnix.ToString(CultureInfo.InvariantCulture),
                ["X-Signature"] = ForgedSha256Signature,
                ["X-Hub-Signature-256"] = ForgedSha256Signature,
                ["Stripe-Signature"] = $"t={staleUnix},v1=0000000000000000000000000000000000000000000000000000000000000000"
            };

            (bool staleAccepted, string staleSummary) = await SendWebhookProbeAsync(
                    context.Client,
                    context.HostContext,
                    probeUrl,
                    replayPayload,
                    staleReplayHeaders,
                    "StaleReplay",
                    endpoint.EndpointId,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (staleAccepted)
            {
                acceptedVectors.Add(staleSummary);
            }

            if (acceptedVectors.Count > 0)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC203,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-345",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? nameof(WebhookForgeryAndReplayScenario),
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Webhook/callback endpoint '{endpoint.EndpointId}' accepted unauthenticated or forged HMAC/replay payload(s) with HTTP 2xx.",
                    Evidence = $"ProbeUrl={probeUrl}; Accepted=[{string.Join(" | ", acceptedVectors)}]",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        return new SecurityScenarioResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    internal static bool IsWebhookCandidate(MApiSecurityEndpointNode endpoint)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        if (route.Contains("webhook", StringComparison.OrdinalIgnoreCase)
            || route.Contains("callback", StringComparison.OrdinalIgnoreCase)
            || route.Contains("/hook", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "ipn", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "hook", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "hooks", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (MApiParameterDescriptor parameter in endpoint.Transport.Parameters)
        {
            if (SignatureHeaderNames.Contains(parameter.Name))
            {
                return true;
            }

            if (string.Equals(parameter.Source, "Header", StringComparison.OrdinalIgnoreCase)
                && parameter.Name.Contains("signature", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(bool Accepted, string Summary)> SendWebhookProbeAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        string probeUrl,
        string jsonPayload,
        IReadOnlyDictionary<string, string>? headers,
        string probeKind,
        string endpointId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, probeUrl)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        if (headers is not null)
        {
            foreach ((string key, string value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        try
        {
            (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    client,
                    request,
                    hostContext,
                    endpointId,
                    MSecurityRuleIds.MSEC203,
                    "Anonymous",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);

            if (timedOut || maybeResponse is null)
            {
                return (false, $"{probeKind}={SecurityEndpointTimeoutGuard.RequestTimedOutReason}");
            }

            using HttpResponseMessage response = maybeResponse;

            int statusCode = (int)response.StatusCode;
            if (statusCode is >= 200 and <= 299)
            {
                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                string snippet = body.Length <= 160 ? body : body[..160] + "...";
                return (true, $"{probeKind}=HTTP {statusCode} ({response.StatusCode}) Body={snippet}");
            }

            return (false, $"{probeKind}=HTTP {statusCode}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[WebhookForgeryAndReplayScenario] {ProbeKind} probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                probeKind,
                endpointId,
                probeUrl,
                ex.Message);
            return (false, $"{probeKind}=Exception:{ex.GetType().Name}");
        }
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
            if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return Guid.NewGuid().ToString("D");
            }

            if (constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("long", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && (paramType.Contains("Int32", StringComparison.OrdinalIgnoreCase)
                    || paramType.Contains("Int64", StringComparison.OrdinalIgnoreCase))))
            {
                return "1";
            }

            return "provider";
        });
    }
}
