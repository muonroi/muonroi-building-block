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

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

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
        bool hasBodyParameter = !string.IsNullOrWhiteSpace(bodyTypeName)
            || endpoint.Transport.Parameters.Any(static p =>
                string.Equals(p.Source, "Body", StringComparison.OrdinalIgnoreCase));
        if (!hasBodyParameter)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(bodyTypeName)
            && (bodyTypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase)
                || bodyTypeName.Contains("IFormCollection", StringComparison.OrdinalIgnoreCase)))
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
            (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    request,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC111,
                    "AuthorizedOwner",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);

            if (timedOut || maybeResponse is null)
            {
                return 0;
            }

            using HttpResponseMessage response = maybeResponse;

            int statusCode = (int)response.StatusCode;
            if (statusCode >= 500 && SecurityEndpointTimeoutGuard.WasDependencyBlockedByScan(response))
            {
                return 1;
            }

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
        if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
        {
            return 0;
        }

        string nestingProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        (HttpRequestMessage? request, string? appliedHeadersEvidence) = await CreateProbeRequestWithEvidenceAsync(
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

        using (request)
        {
            request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, nestingProbeId);

            try
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC111,
                        "AuthorizedOwner",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    return 0;
                }

                using HttpResponseMessage response = maybeResponse;

                int statusCode = (int)response.StatusCode;
                if (statusCode >= 500 && SecurityEndpointTimeoutGuard.WasDependencyBlockedByScan(response))
                {
                    return 1;
                }

                if (statusCode >= 500)
                {
                    string body = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                    string snippet = TruncateBody(body);
                    string? nestingDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, nestingProbeId);

                    // Baseline check: verify a minimal valid JSON payload "{}" (or a populated minimal JSON body
                    // when C# 11 'required' properties cause "{}" itself to fail deserialization and trigger CWE-476)
                    // does NOT crash in pre-deserialization auth/infra middleware.
                    bool hasCleanBaseline = await HasCleanNonCrashingBaselineAsync(
                            context,
                            method,
                            probeUrl,
                            endpoint,
                            nestingDiagnostics,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!hasCleanBaseline)
                    {
                        return 1;
                    }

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

                    string appliedHeadersSuffix = string.IsNullOrWhiteSpace(appliedHeadersEvidence)
                        ? string.Empty
                        : $"; AppliedHeaders=[{appliedHeadersEvidence}]";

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
                            Evidence = $"ProbeKind=UnboundNullBodyCrash; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; NestingStatus={statusCode}; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); ServerException={serverException}; Body={snippet}{appliedHeadersSuffix}",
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
                            Evidence = $"ProbeKind=DeepJsonNesting; Depth={DeepNestingDepth}; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; ProbeUrl={probeUrl}; Status=HTTP {statusCode} ({response.StatusCode}); Body={snippet}{appliedHeadersSuffix}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
                else if (endpoint.Transport.HasUncheckedRecordWithOnBody)
                {
                    // Even when deep JSON nesting returned < 500 (e.g., rejected early by custom STJ depth settings),
                    // directly confirm static IL 'record with' null-dereference endpoints with "null" and "{" probes.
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
                        bool hasCleanBaseline = await HasCleanNonCrashingBaselineAsync(
                                context,
                                method,
                                probeUrl,
                                endpoint,
                                controlNullDiag ?? controlMalformedDiag,
                                logger,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (hasCleanBaseline)
                        {
                            int crashStatus = controlNullStatus >= 500 ? controlNullStatus : controlMalformedStatus;
                            string serverException = ResolveServerExceptionLabel(
                                null,
                                controlNullDiag,
                                controlMalformedDiag,
                                string.Empty);
                            string appliedHeadersSuffix = string.IsNullOrWhiteSpace(appliedHeadersEvidence)
                                ? string.Empty
                                : $"; AppliedHeaders=[{appliedHeadersEvidence}]";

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
                                Message = $"Endpoint '{endpoint.EndpointId}' crashed with HTTP {crashStatus} on null/malformed request body (NullReferenceException / unbound model body), NOT deep JSON nesting DoS.",
                                Evidence = $"ProbeKind=UnboundNullBodyCrash; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; NestingStatus={statusCode}; ProbeUrl={probeUrl}; Status=HTTP {crashStatus} (InternalServerError); ServerException={serverException}{appliedHeadersSuffix}",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });
                        }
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

                    string appliedHeadersSuffix = string.IsNullOrWhiteSpace(appliedHeadersEvidence)
                        ? string.Empty
                        : $"; AppliedHeaders=[{appliedHeadersEvidence}]";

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
                                + (string.IsNullOrWhiteSpace(controlMalformedDiag) ? string.Empty : $"; ControlMalformedDiag={controlMalformedDiag}")
                                + appliedHeadersSuffix,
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
                            Evidence = $"ProbeKind=DeepJsonNesting; Depth={DeepNestingDepth}; ControlNullStatus={controlNullStatus}; ControlMalformedStatus={controlMalformedStatus}; ProbeUrl={probeUrl}; Exception={ex.GetType().Name}: {ex.Message}{appliedHeadersSuffix}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
            }
        }

        return 1;
    }

    private static async Task<bool> HasCleanNonCrashingBaselineAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string? primaryDiagnostics,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        (int emptyObjectStatus, string? emptyObjectDiag) = await SendControlProbeAsync(
                context,
                method,
                probeUrl,
                endpoint,
                "{}",
                logger,
                cancellationToken)
            .ConfigureAwait(false);

        // Any HTTP < 500 response (200/204/400/404/422, etc.) proves the middleware/auth pipeline succeeded
        // and the endpoint handles valid JSON cleanly without crashing.
        if (emptyObjectStatus is > 0 and < 500)
        {
            return true;
        }

        // If "{}" returned 500, check whether a populated minimal JSON body (satisfying C# 11 'required'
        // properties) returns < 500. When a record/DTO has a 'required' property, System.Text.Json fails
        // deserializing "{}", leaving the [FromBody] parameter null and triggering the exact CWE-476 NRE!
        string? populatedJson = BuildMinimalValidBaselineJson(endpoint);
        if (!string.IsNullOrWhiteSpace(populatedJson)
            && !string.Equals(populatedJson, "{}", StringComparison.Ordinal))
        {
            (int populatedStatus, _) = await SendControlProbeAsync(
                    context,
                    method,
                    probeUrl,
                    endpoint,
                    populatedJson,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (populatedStatus is > 0 and < 500)
            {
                return true;
            }
        }

        // If static IL already proved an unchecked 'record with' dereference on the [FromBody] parameter
        // AND runtime diagnostics explicitly captured NullReferenceException, confirm rather than discarding.
        bool isConfirmedNullRef =
            (!string.IsNullOrWhiteSpace(emptyObjectDiag)
                && emptyObjectDiag.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(primaryDiagnostics)
                && primaryDiagnostics.Contains("NullReferenceException", StringComparison.OrdinalIgnoreCase));

        return endpoint.Transport.HasUncheckedRecordWithOnBody && isConfirmedNullRef;
    }

    private static string? BuildMinimalValidBaselineJson(MApiSecurityEndpointNode endpoint)
    {
        IReadOnlyList<MFieldConstraintDescriptor>? fields = endpoint.ValidationAndStorage?.FieldConstraints;
        if (fields is null || fields.Count == 0)
        {
            return null;
        }

        Dictionary<string, object?> sample = new(StringComparer.Ordinal);
        foreach (MFieldConstraintDescriptor field in fields)
        {
            if (string.IsNullOrWhiteSpace(field.FieldPath) || field.FieldPath.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            string jsonName = char.IsLower(field.FieldPath[0])
                ? field.FieldPath
                : char.ToLowerInvariant(field.FieldPath[0]) + field.FieldPath[1..];

            if (!sample.ContainsKey(jsonName))
            {
                sample[jsonName] = CreateMinimalFieldSampleValue(field);
            }
        }

        return sample.Count == 0 ? null : JsonSerializer.Serialize(sample);
    }

    private static object CreateMinimalFieldSampleValue(MFieldConstraintDescriptor field)
    {
        string typeName = field.TypeName ?? string.Empty;
        if (typeName.Contains("IReadOnlyList", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("IReadOnlyCollection", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("IList", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("ICollection", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("IEnumerable", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("List`1", StringComparison.OrdinalIgnoreCase)
            || typeName.EndsWith("[]", StringComparison.Ordinal))
        {
            return Array.Empty<object>();
        }

        if (typeName.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            return "00000000-0000-0000-0000-000000000001";
        }

        if (typeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (typeName.Contains("Int", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Single", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (typeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
        {
            return "2026-01-01T00:00:00Z";
        }

        if (field.IsEmail)
        {
            return "probe@example.invalid";
        }

        return "sample";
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
            (HttpResponseMessage? maybeControlResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    controlRequest,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC111,
                    "AuthorizedOwner",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);

            if (timedOut || maybeControlResponse is null)
            {
                return (0, SecurityEndpointTimeoutGuard.RequestTimedOutReason);
            }

            using HttpResponseMessage controlResponse = maybeControlResponse;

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
        (HttpRequestMessage? request, _) = await CreateProbeRequestWithEvidenceAsync(
                context,
                method,
                probeUrl,
                endpoint,
                payload,
                cancellationToken)
            .ConfigureAwait(false);

        return request;
    }

    private static async Task<(HttpRequestMessage? Request, string? AppliedHeadersEvidence)> CreateProbeRequestWithEvidenceAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string payload,
        CancellationToken cancellationToken)
    {
        if (context.AuthAdapter is not null
            && context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            IReadOnlyList<string> requiredRoles = MergeUniqueValues(
                endpoint.EndpointAuth.Roles,
                endpoint.Mediator?.Roles);
            IReadOnlyList<string> requiredPermissions = MergeUniqueValues(
                endpoint.EndpointAuth.Permissions.Select(static p => p.PermissionName).ToList(),
                endpoint.Mediator?.Permissions);

            SecurityPersonaAuthRequest authRequest = new()
            {
                Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                Endpoint = endpoint,
                HostServices = context.HostContext.Services,
                TenantId = context.TenantAId,
                HeaderTenantId = context.TenantAId,
                UserId = context.UserAId,
                HttpClient = context.Client,
                RequiredRoles = requiredRoles,
                RequiredPermissions = requiredPermissions
            };

            SecurityAuthEnvelope envelope = await context.AuthAdapter
                .AuthenticateAsync(authRequest, cancellationToken)
                .ConfigureAwait(false);

            if (envelope.IsSupported)
            {
                HttpRequestMessage authedRequest = new(method, probeUrl)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                envelope.ApplyTo(authedRequest);
                string? appliedEvidence = FormatNonSecretAppliedHeaders(envelope);
                return (authedRequest, appliedEvidence);
            }
        }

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
            return (request, null);
        }

        return (new HttpRequestMessage(method, probeUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        }, null);
    }

    private static IReadOnlyList<string> MergeUniqueValues(
        IReadOnlyList<string>? primary,
        IReadOnlyList<string>? secondary)
    {
        if ((primary is null || primary.Count == 0) && (secondary is null || secondary.Count == 0))
        {
            return [];
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> merged = [];

        if (primary is not null)
        {
            foreach (string value in primary)
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value.Trim()))
                {
                    merged.Add(value.Trim());
                }
            }
        }

        if (secondary is not null)
        {
            foreach (string value in secondary)
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value.Trim()))
                {
                    merged.Add(value.Trim());
                }
            }
        }

        return merged;
    }

    private static string? FormatNonSecretAppliedHeaders(SecurityAuthEnvelope envelope)
    {
        // Emit non-JWT custom/dev/tenant headers into evidence so reproducers reflect the real auth scheme.
        if (!string.IsNullOrWhiteSpace(envelope.BearerToken) && envelope.Headers.Count == 0)
        {
            return null;
        }

        Dictionary<string, string> entries = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(envelope.TenantHeaderName)
            && !string.IsNullOrWhiteSpace(envelope.TenantHeaderValue))
        {
            entries[envelope.TenantHeaderName] = envelope.TenantHeaderValue;
        }

        foreach (KeyValuePair<string, string> kv in envelope.Headers)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
            {
                continue;
            }

            string value = IsSensitiveAuthHeaderName(kv.Key) ? $"<{kv.Key.ToUpperInvariant().Replace('-', '_')}>" : kv.Value;
            entries[kv.Key] = value;
        }

        if (entries.Count == 0)
        {
            return null;
        }

        return string.Join(", ", entries.Select(static kv => $"{kv.Key}:{kv.Value}"));
    }

    private static bool IsSensitiveAuthHeaderName(string headerName)
    {
        return headerName.Contains("Authorization", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("Api-Key", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("Cookie", StringComparison.OrdinalIgnoreCase);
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
