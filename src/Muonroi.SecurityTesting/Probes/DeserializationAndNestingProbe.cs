using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Probes;

/// <summary>
/// Built-in OSS IAST sink probe (<c>MSEC111</c>) that tests JSON body endpoints (<c>POST</c>/<c>PUT</c>/<c>PATCH</c>)
/// for unsafe polymorphic <c>$type</c> deserialization activation/echo and unhandled deep JSON nesting DoS crashes.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class DeserializationAndNestingProbe : ISecurityIastProbe
{
    private const string PolymorphicTypePayload =
        "{\"$type\":\"System.Diagnostics.Process, System.Diagnostics.Process\",\"StartInfo\":{\"FileName\":\"cmd.exe\"},\"probe\":\"muonroi_deser\"}";

    private const int DeepNestingDepth = 128;

    private static readonly string DeepNestingPayload = BuildDeepNestingPayload(DeepNestingDepth);

    private static readonly string[] PolymorphicServerErrorMarkers =
    [
        "System.Diagnostics.Process",
        "ProcessStartInfo",
        "TypeNameHandling",
        "JsonDerivedType",
        "Cannot deserialize",
        "SerializationException",
        "JsonSerializationException"
    ];

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private readonly ILogger<DeserializationAndNestingProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeserializationAndNestingProbe"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public DeserializationAndNestingProbe(ILogger<DeserializationAndNestingProbe>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(DeserializationAndNestingProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC111;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<DeserializationAndNestingProbe>>()
            ?? (ILogger)NullLogger<DeserializationAndNestingProbe>.Instance;

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsJsonBodyEndpointCandidate(endpoint))
            {
                continue;
            }

            string probeUrl = BuildProbeUrl(endpoint);
            HttpMethod method = new(endpoint.Transport.HttpMethod);

            // Probe 1: Polymorphic $type injection
            probesExecuted += await ExecutePolymorphicTypeProbeAsync(
                    context,
                    endpoint,
                    method,
                    probeUrl,
                    findings,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            // Probe 2: Deep JSON nesting bomb (128 nested objects)
            probesExecuted += await ExecuteDeepNestingProbeAsync(
                    context,
                    endpoint,
                    method,
                    probeUrl,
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

    internal static bool IsJsonBodyEndpointCandidate(MApiSecurityEndpointNode endpoint)
    {
        string method = endpoint.Transport.HttpMethod;
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(method, "PATCH", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? bodyTypeName = endpoint.Transport.RequestBodyTypeName;
        if (string.IsNullOrWhiteSpace(bodyTypeName))
        {
            return false;
        }

        if (bodyTypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase)
            || bodyTypeName.Contains("IFormCollection", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (MApiParameterDescriptor parameter in endpoint.Transport.Parameters)
        {
            if (parameter.TypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase)
                || parameter.TypeName.Contains("IFormCollection", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<int> ExecutePolymorphicTypeProbeAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        HttpMethod method,
        string probeUrl,
        List<MSecurityFinding> findings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage? request = await CreateProbeRequestAsync(
                context,
                method,
                probeUrl,
                endpoint,
                PolymorphicTypePayload,
                cancellationToken)
            .ConfigureAwait(false);

        if (request is null)
        {
            return 0;
        }

        try
        {
            using HttpResponseMessage response = await context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            int statusCode = (int)response.StatusCode;
            string body = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (statusCode >= 500 && ContainsPolymorphicErrorMarker(body))
            {
                string snippet = TruncateBody(body);
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A08:2025",
                    CweId = "CWE-502",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Endpoint '{endpoint.EndpointId}' returned HTTP {statusCode} referencing polymorphic deserialization / Process type handling when probed with untrusted $type JSON.",
                    Evidence = $"ProbeKind=PolymorphicType; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); Body={snippet}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
            else if (statusCode is >= 200 and <= 299 && ContainsPolymorphicEchoMarker(body))
            {
                string snippet = TruncateBody(body);
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A08:2025",
                    CweId = "CWE-502",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Endpoint '{endpoint.EndpointId}' accepted and echoed untrusted polymorphic $type metadata (System.Diagnostics.Process / cmd.exe) with HTTP {statusCode}.",
                    Evidence = $"ProbeKind=PolymorphicTypeEcho; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); Body={snippet}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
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
                "[DeserializationAndNestingProbe] Polymorphic $type probe threw {ExceptionType} for {EndpointId} ({ProbeUrl}): {Message}",
                ex.GetType().Name,
                endpoint.EndpointId,
                probeUrl,
                ex.Message);

            if (IsServerDeserializationException(ex))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A08:2025",
                    CweId = "CWE-502",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"Endpoint '{endpoint.EndpointId}' threw unhandled {ex.GetType().Name} referencing polymorphic deserialization when probed with untrusted $type JSON.",
                    Evidence = $"ProbeKind=PolymorphicType; ProbeUrl={probeUrl}; Exception={ex.GetType().Name}: {ex.Message}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        return 1;
    }

    private async Task<int> ExecuteDeepNestingProbeAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        HttpMethod method,
        string probeUrl,
        List<MSecurityFinding> findings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string nestingProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        using HttpRequestMessage? request = await CreateProbeRequestAsync(
                context,
                method,
                probeUrl,
                endpoint,
                DeepNestingPayload,
                cancellationToken)
            .ConfigureAwait(false);

        if (request is null)
        {
            return 0;
        }

        request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, nestingProbeId);

        try
        {
            using HttpResponseMessage response = await context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            int statusCode = (int)response.StatusCode;
            if (statusCode >= 500)
            {
                // Baseline check: verify a minimal valid JSON payload "{}" does NOT also return HTTP 500
                // (e.g., from an authorization/permission filter throwing before JSON deserialization).
                using HttpRequestMessage? baselineRequest = await CreateProbeRequestAsync(
                        context,
                        method,
                        probeUrl,
                        endpoint,
                        "{}",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (baselineRequest is not null)
                {
                    using HttpResponseMessage baselineResponse = await context.Client
                        .SendAsync(baselineRequest, cancellationToken)
                        .ConfigureAwait(false);
                    if ((int)baselineResponse.StatusCode >= 500)
                    {
                        return 1;
                    }
                }

                string body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                string snippet = TruncateBody(body);
                string? nestingDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, nestingProbeId);

                // Control probe differential: send minimal "null" and malformed "{" bodies to distinguish
                // unbound/null-body NullReferenceException (CWE-476 Medium) from true deep JSON nesting DoS (CWE-502 High).
                (int controlNullStatus, string? controlNullDiag) = await SendControlProbeAsync(
                        context,
                        method,
                        probeUrl,
                        endpoint,
                        "null",
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                (int controlMalformedStatus, string? controlMalformedDiag) = await SendControlProbeAsync(
                        context,
                        method,
                        probeUrl,
                        endpoint,
                        "{",
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (controlNullStatus >= 500 || controlMalformedStatus >= 500)
                {
                    string serverException = ResolveServerExceptionLabel(
                        nestingDiagnostics,
                        controlNullDiag,
                        controlMalformedDiag,
                        snippet);

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC111,
                        Severity = MSecuritySeverity.Medium,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-476",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Endpoint '{endpoint.EndpointId}' crashed with HTTP {statusCode} on null/malformed request body (NullReferenceException / unbound model body), NOT deep JSON nesting DoS.",
                        Evidence = $"ProbeKind=UnboundNullBodyCrash; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; NestingStatus={statusCode}; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); ServerException={serverException}; Body={snippet}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
                else if (controlNullStatus is >= 400 and <= 499 && controlMalformedStatus is >= 400 and <= 499
                    || (controlNullStatus < 500 && controlMalformedStatus is >= 400 and <= 499))
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC111,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A08:2025",
                        CweId = "CWE-502",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Endpoint '{endpoint.EndpointId}' crashed with HTTP {statusCode} ({response.StatusCode}) on a {DeepNestingDepth}-level deeply nested JSON payload instead of rejecting safely with HTTP 400.",
                        Evidence = $"ProbeKind=DeepJsonNesting; Depth={DeepNestingDepth}; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); Body={snippet}",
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
                "[DeserializationAndNestingProbe] Deep JSON nesting probe threw {ExceptionType} for {EndpointId} ({ProbeUrl}): {Message}",
                ex.GetType().Name,
                endpoint.EndpointId,
                probeUrl,
                ex.Message);

            bool isNullRef = ex is NullReferenceException || ex.InnerException is NullReferenceException;
            if (isNullRef || IsServerNestingCrashException(ex))
            {
                (int controlNullStatus, string? controlNullDiag) = await SendControlProbeAsync(
                        context,
                        method,
                        probeUrl,
                        endpoint,
                        "null",
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                (int controlMalformedStatus, string? controlMalformedDiag) = await SendControlProbeAsync(
                        context,
                        method,
                        probeUrl,
                        endpoint,
                        "{",
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (isNullRef || controlNullStatus >= 500 || controlMalformedStatus >= 500)
                {
                    string serverException = $"{ex.GetType().Name}: {ex.Message}";
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC111,
                        Severity = MSecuritySeverity.Medium,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-476",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Endpoint '{endpoint.EndpointId}' crashed with HTTP 500 on null/malformed request body (NullReferenceException / unbound model body), NOT deep JSON nesting DoS.",
                        Evidence = $"ProbeKind=UnboundNullBodyCrash; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; NestingStatus=500; ProbeUrl={probeUrl}; ServerException={serverException}"
                            + (string.IsNullOrWhiteSpace(controlNullDiag) ? string.Empty : $"; ControlNullDiag={controlNullDiag}")
                            + (string.IsNullOrWhiteSpace(controlMalformedDiag) ? string.Empty : $"; ControlMalformedDiag={controlMalformedDiag}"),
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
                else if (controlNullStatus < 500 && controlMalformedStatus is >= 400 and <= 499)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC111,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A08:2025",
                        CweId = "CWE-502",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName ?? nameof(DeserializationAndNestingProbe),
                        LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                        Message = $"Endpoint '{endpoint.EndpointId}' threw unhandled {ex.GetType().Name} on a {DeepNestingDepth}-level deeply nested JSON payload instead of rejecting safely with HTTP 400.",
                        Evidence = $"ProbeKind=DeepJsonNesting; Depth={DeepNestingDepth}; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; ProbeUrl={probeUrl}; Exception={ex.GetType().Name}: {ex.Message}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
            }
        }

        return 1;
    }

    private static async Task<(int StatusCode, string? Diagnostics)> SendControlProbeAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string controlPayload,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string controlProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        using HttpRequestMessage? controlRequest = await CreateProbeRequestAsync(
                context,
                method,
                probeUrl,
                endpoint,
                controlPayload,
                cancellationToken)
            .ConfigureAwait(false);

        if (controlRequest is null)
        {
            return (0, null);
        }

        controlRequest.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, controlProbeId);

        try
        {
            using HttpResponseMessage controlResponse = await context.Client
                .SendAsync(controlRequest, cancellationToken)
                .ConfigureAwait(false);

            int status = (int)controlResponse.StatusCode;
            string? diag = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, controlProbeId);
            return (status, diag);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger.LogDebug(
                ex,
                "[DeserializationAndNestingProbe] Control probe ({Payload}) transport error on {EndpointId}: {Message}",
                controlPayload,
                endpoint.EndpointId,
                ex.Message);
            return (0, $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[DeserializationAndNestingProbe] Control probe ({Payload}) threw server exception on {EndpointId}: {Message}",
                controlPayload,
                endpoint.EndpointId,
                ex.Message);
            return (StatusCodes.Status500InternalServerError, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string ResolveServerExceptionLabel(
        string? nestingDiag,
        string? controlNullDiag,
        string? controlMalformedDiag,
        string bodySnippet)
    {
        foreach (string? diag in new[] { controlNullDiag, controlMalformedDiag, nestingDiag })
        {
            if (string.IsNullOrWhiteSpace(diag))
            {
                continue;
            }

            const string prefix = "ServerException=";
            int idx = diag.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                return diag[(idx + prefix.Length)..].Trim();
            }

            return diag.Trim();
        }

        return string.IsNullOrWhiteSpace(bodySnippet) ? "none" : bodySnippet;
    }

    private static async Task<HttpRequestMessage?> CreateProbeRequestAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string payload,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context
            .CreateAuthenticatedRequestAsync(
                method,
                probeUrl,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                payload,
                cancellationToken)
            .ConfigureAwait(false);

        if (request is not null)
        {
            return request;
        }

        return new HttpRequestMessage(method, probeUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }

    private static bool ContainsPolymorphicErrorMarker(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (string marker in PolymorphicServerErrorMarkers)
        {
            if (body.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsPolymorphicEchoMarker(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        return body.Contains("System.Diagnostics.Process", StringComparison.OrdinalIgnoreCase)
            || body.Contains("\"FileName\":\"cmd.exe\"", StringComparison.OrdinalIgnoreCase)
            || body.Contains("\"FileName\": \"cmd.exe\"", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsServerDeserializationException(Exception ex)
    {
        if (ex is HttpRequestException)
        {
            return false;
        }

        string details = $"{ex.GetType().FullName}: {ex.Message} {ex.InnerException?.GetType().FullName} {ex.InnerException?.Message}";
        return details.Contains("TypeNameHandling", StringComparison.OrdinalIgnoreCase)
            || details.Contains("SerializationException", StringComparison.OrdinalIgnoreCase)
            || details.Contains("JsonSerializationException", StringComparison.OrdinalIgnoreCase)
            || details.Contains("System.Diagnostics.Process", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsServerNestingCrashException(Exception ex)
    {
        if (ex is HttpRequestException)
        {
            return false;
        }

        if (ex is JsonException || ex.InnerException is JsonException)
        {
            return true;
        }

        string typeName = ex.GetType().Name;
        return typeName.Contains("Json", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Serialization", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildDeepNestingPayload(int depth)
    {
        StringBuilder sb = new(depth * 7 + 1);
        for (int i = 0; i < depth; i++)
        {
            sb.Append("{\"a\":");
        }

        sb.Append('1');
        sb.Append('}', depth);
        return sb.ToString();
    }

    private static string TruncateBody(string body)
        => body.Length <= 200 ? body : body[..200] + "...";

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
