using System.Collections;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module (<c>MSEC304</c>) implementing Inside-Out differential and REST contract checks:
/// <list type="number">
/// <item><description>Safe-Method Side-Effect Verification: detects <c>GET</c> endpoints that insert, delete, or mutate EF Core database rows (<c>CWE-650</c>).</description></item>
/// <item><description>Error Envelope &amp; Stack-Trace Leakage Verification: detects non-Development HTTP <c>500</c> responses exposing raw CLR stack traces (<c>CWE-209</c>).</description></item>
/// <item><description>Opt-in Strict REST Contract Checks: when <see cref="MuonroiSecurityTestOptions.EnableStrictRestContractChecks"/> is enabled, flags <c>4xx</c>/<c>5xx</c> responses missing a JSON or ProblemDetails content type.</description></item>
/// </list>
/// </summary>
/// <param name="options">Optional security test options governing opt-in strict REST contract checks.</param>
/// <param name="logger">Optional structured logger.</param>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class InsideOutDifferentialOracle(
    MuonroiSecurityTestOptions? options = null,
    ILogger<InsideOutDifferentialOracle>? logger = null) : ISecurityDeepSimulationModule
{
    internal const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";

    private const string NonExistentGuidId = "00000000-0000-0000-0000-000000000000";
    private const string MalformedJsonPayload = "{\"broken\": [1, 2, ";

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly MethodInfo? DbContextSetGenericMethod = typeof(DbContext)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(DbContext.Set), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 0);

    private static readonly MethodInfo? AsNoTrackingGenericMethod = typeof(EntityFrameworkQueryableExtensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(EntityFrameworkQueryableExtensions.AsNoTracking), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 1);

    private static readonly MethodInfo? IgnoreQueryFiltersGenericMethod = typeof(EntityFrameworkQueryableExtensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 1);

    /// <inheritdoc />
    public string Name => nameof(InsideOutDifferentialOracle);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? context.HostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<InsideOutDifferentialOracle>>()
            ?? (ILogger)NullLogger<InsideOutDifferentialOracle>.Instance;

        string environmentName = context.HostContext.Services.GetService<IHostEnvironment>()?.EnvironmentName
            ?? context.Graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<string>? environmentHealthGaps = ExtractEnvironmentHealthGaps(context.HostContext.Properties);

        IReadOnlyList<Type> dbContextTypes = DiscoverDbContextTypes(context);
        List<MSecurityFinding> findings = [];
        HashSet<string> reportedStackTraceEndpoints = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reportedStrictRestEndpoints = new(StringComparer.OrdinalIgnoreCase);
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            // Skip SignalR Hub / WebSocket transport routes (non-REST protocol endpoints).
            if (IsSignalRHubRoute(endpoint.Transport.RouteTemplate))
            {
                continue;
            }

            string verb = endpoint.Transport.HttpMethod;
            bool isGet = string.Equals(verb, "GET", StringComparison.OrdinalIgnoreCase);
            bool hasRoutePlaceholders = RoutePlaceholderRegex.IsMatch(endpoint.Transport.RouteTemplate ?? string.Empty);
            bool isFormOrMultipart = endpoint.Transport.Parameters.Any(static p =>
                string.Equals(p.Source, "Form", StringComparison.OrdinalIgnoreCase)
                || p.TypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase));
            bool isBodyVerb = string.Equals(verb, "POST", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verb, "PUT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verb, "PATCH", StringComparison.OrdinalIgnoreCase);

            // 1. Safe-Method Side-Effect Verification for GET endpoints
            if (isGet)
            {
                string probeUrl = BuildProbeUrl(endpoint, useNonExistentId: false);
                Dictionary<string, EntityTableSnapshot> beforeSnapshot = dbContextTypes.Count > 0
                    ? CaptureDbSnapshot(context.HostContext.Services, dbContextTypes, effectiveLogger, effectiveOptions)
                    : [];

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            HttpMethod.Get,
                            probeUrl,
                            endpoint,
                            jsonBody: null,
                            cancellationToken)
                        .ConfigureAwait(false);

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    if (dbContextTypes.Count > 0)
                    {
                        Dictionary<string, EntityTableSnapshot> afterSnapshot = CaptureDbSnapshot(
                            context.HostContext.Services,
                            dbContextTypes,
                            effectiveLogger,
                            effectiveOptions);

                        List<string> dbChanges = DiffSnapshots(beforeSnapshot, afterSnapshot);
                        if (dbChanges.Count > 0)
                        {
                            string changeSummary = string.Join("; ", dbChanges);
                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC304,
                                Severity = MSecuritySeverity.High,
                                OwaspApiCategory = "API8:2023",
                                OwaspTop10Category = "A04:2025",
                                CweId = "CWE-650",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                                LocationMember = endpoint.Transport.ActionMethodName ?? "SafeMethodSideEffect",
                                Message = $"Safe HTTP GET endpoint '{endpoint.EndpointId}' caused database side-effects ({changeSummary}). Safe HTTP methods must be read-only and free of state mutations.",
                                Evidence = $"Method=GET; ProbeUrl={probeUrl}; Status=HTTP {(int)response.StatusCode}; DbChanges=[{changeSummary}]",
                                IsRuntimeFinding = true,
                                IsSuppressedByBaseline = false
                            });
                        }
                    }

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "SafeGet",
                        probeUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] GET side-effect probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        probeUrl,
                        ex.Message);
                }
            }

            // 2a. Non-existent ID probe (00000000-0000-0000-0000-000000000000) for parameterized routes
            // Skip multipart/form upload endpoints where sending application/json {} only yields expected HTTP 415.
            if (hasRoutePlaceholders && !isFormOrMultipart && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string nonExistentUrl = BuildProbeUrl(endpoint, useNonExistentId: true);
                string? body = isBodyVerb ? "{}" : null;

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            new HttpMethod(verb),
                            nonExistentUrl,
                            endpoint,
                            body,
                            cancellationToken)
                        .ConfigureAwait(false);

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "NonExistentId",
                        nonExistentUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Non-existent ID probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        nonExistentUrl,
                        ex.Message);
                }
            }

            // 2b. Malformed JSON probe for body-bearing endpoints
            if (isBodyVerb && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string malformedUrl = BuildProbeUrl(endpoint, useNonExistentId: true);

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            new HttpMethod(verb),
                            malformedUrl,
                            endpoint,
                            MalformedJsonPayload,
                            cancellationToken)
                        .ConfigureAwait(false);

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "MalformedJson",
                        malformedUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Malformed JSON probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        malformedUrl,
                        ex.Message);
                }
            }

            // 2c. Unauthenticated auth-middleware rejection envelope check (opt-in strict REST contract checks)
            if (effectiveOptions.EnableStrictRestContractChecks
                && !endpoint.EndpointAuth.HasAllowAnonymous
                && !endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !reportedStrictRestEndpoints.Contains(endpoint.EndpointId)
                && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string authProbeUrl = BuildProbeUrl(endpoint, useNonExistentId: false);
                try
                {
                    using HttpRequestMessage anonRequest = new(new HttpMethod(verb), authProbeUrl);
                    if (isBodyVerb)
                    {
                        anonRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    }

                    (HttpResponseMessage? maybeAnonResponse, bool anonTimedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            anonRequest,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "Anonymous",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (anonTimedOut || maybeAnonResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage anonResponse = maybeAnonResponse;

                    probesExecuted++;
                    string anonBody = await anonResponse.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    // Avoid false positives on standard ASP.NET Core empty 401 challenges (WWW-Authenticate only);
                    // flag non-JSON payloads (e.g. text/plain or text/html) or 5xx trace leaks on auth rejection.
                    bool hasNonEmptyBody = !string.IsNullOrWhiteSpace(anonBody);
                    int anonStatus = (int)anonResponse.StatusCode;
                    if (hasNonEmptyBody || anonStatus >= StatusCodes.Status500InternalServerError)
                    {
                        EvaluateErrorEnvelopeAndContract(
                            endpoint,
                            probeKind: "AuthMiddlewareRejection",
                            authProbeUrl,
                            anonResponse,
                            anonBody,
                            isDevelopment,
                            environmentName,
                            enableStrictRestContractChecks: true,
                            environmentHealthGaps,
                            effectiveLogger,
                            findings,
                            reportedStackTraceEndpoints,
                            reportedStrictRestEndpoints);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Auth-middleware rejection envelope probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        authProbeUrl,
                        ex.Message);
                }
            }
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            FlowChainsExecuted = 0
        };
    }

    private static void EvaluateErrorEnvelopeAndContract(
        MApiSecurityEndpointNode endpoint,
        string probeKind,
        string probeUrl,
        HttpResponseMessage response,
        string responseBody,
        bool isDevelopment,
        string environmentName,
        bool enableStrictRestContractChecks,
        IReadOnlyList<string>? environmentHealthGaps,
        ILogger effectiveLogger,
        List<MSecurityFinding> findings,
        HashSet<string> reportedStackTraceEndpoints,
        HashSet<string> reportedStrictRestEndpoints)
    {
        int statusCode = (int)response.StatusCode;

        // Aspect 2 Step 1b/1c: Any 5xx correlated to a recorded blocked or escaped outbound call is
        // DependencyBlockedByScan (already recorded as NotEvaluated by SecurityEndpointTimeoutGuard) —
        // never emit MSEC304 High/Medium for scan-blocked downstream failures, even with a stack trace.
        if (statusCode >= StatusCodes.Status500InternalServerError
            && SecurityEndpointTimeoutGuard.WasDependencyBlockedByScan(response))
        {
            return;
        }

        // Check 2: Stack-Trace Leakage Verification in non-Development 500 responses
        if (!isDevelopment
            && statusCode == StatusCodes.Status500InternalServerError
            && ContainsRawStackTrace(responseBody)
            && reportedStackTraceEndpoints.Add(endpoint.EndpointId))
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC304,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A05:2025",
                CweId = "CWE-209",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                LocationMember = endpoint.Transport.ActionMethodName ?? "ErrorEnvelope",
                Message = $"Endpoint '{endpoint.EndpointId}' returned HTTP 500 leaking a raw CLR stack trace in non-Development environment '{environmentName}'. Configure a global exception handler returning sanitized RFC 7807 ProblemDetails.",
                Evidence = $"ProbeKind={probeKind}; ProbeUrl={probeUrl}; Status=HTTP {statusCode}; Environment={environmentName}; Excerpt={Truncate(responseBody, 250)}",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });
        }

        // Standard ASP.NET Core MapHealthChecks endpoints intentionally return HTTP 503 with text/plain ("Unhealthy")
        // when readiness/liveness dependencies are degraded; this is framework behavior, not a REST contract defect.
        if (statusCode == StatusCodes.Status503ServiceUnavailable
            && IsHealthProbeRoute(endpoint.Transport.RouteTemplate, probeUrl))
        {
            if (environmentHealthGaps is { Count: > 0 })
            {
                effectiveLogger.LogWarning(
                    "[InsideOutDifferentialOracle] Health endpoint '{EndpointId}' ({ProbeUrl}) returned HTTP 503; suppressing MSEC304 because startup health preflight recorded {GapCount} environment gap(s): {Gaps}",
                    endpoint.EndpointId,
                    probeUrl,
                    environmentHealthGaps.Count,
                    string.Join(" | ", environmentHealthGaps));
            }
            else
            {
                effectiveLogger.LogInformation(
                    "[InsideOutDifferentialOracle] Health endpoint '{EndpointId}' ({ProbeUrl}) returned standard ASP.NET Core HTTP 503 health response; skipping MSEC304 strict REST contract finding.",
                    endpoint.EndpointId,
                    probeUrl);
            }

            return;
        }

        // Check 3: Opt-in Strict REST Contract Checks for 4xx/5xx error envelopes
        // Allow standard empty 401/403 auth challenges (WWW-Authenticate only) to avoid false positives on JwtBearer defaults.
        bool isEmptyAuthChallenge = (statusCode == StatusCodes.Status401Unauthorized || statusCode == StatusCodes.Status403Forbidden)
            && string.IsNullOrWhiteSpace(responseBody);
        if (enableStrictRestContractChecks
            && statusCode is >= 400 and <= 599
            && !isEmptyAuthChallenge
            && !HasJsonOrProblemDetailsContentType(response)
            && reportedStrictRestEndpoints.Add(endpoint.EndpointId))
        {
            string actualMediaType = response.Content.Headers.ContentType?.MediaType ?? "<missing>";
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC304,
                Severity = MSecuritySeverity.Info,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A05:2025",
                CweId = "CWE-755",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                LocationMember = endpoint.Transport.ActionMethodName ?? "StrictRestContract",
                Message = $"Endpoint '{endpoint.EndpointId}' returned HTTP {statusCode} without a JSON or ProblemDetails Content-Type (actual: '{actualMediaType}').",
                Evidence = $"ProbeKind={probeKind}; ProbeUrl={probeUrl}; Status=HTTP {statusCode}; ContentType={actualMediaType}",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });
        }
    }

    internal static bool IsHealthProbeRoute(string? routeTemplate, string? probeUrl)
    {
        return MatchesHealthProbePath(routeTemplate) || MatchesHealthProbePath(probeUrl);
    }

    private static bool MatchesHealthProbePath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string path = candidate.Trim();
        int queryIdx = path.IndexOf('?');
        if (queryIdx >= 0)
        {
            path = path[..queryIdx];
        }

        string trimmed = path.Trim('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "health", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("health/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "healthz", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("healthz/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "ready", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ready/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "readyz", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("readyz/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "live", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("live/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "livez", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("livez/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.EndsWith("/health", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/health/ready", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/health/live", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/healthz", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/readyz", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/livez", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string>? ExtractEnvironmentHealthGaps(IDictionary<string, object?> properties)
    {
        if (!properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? raw) || raw is null)
        {
            return null;
        }

        if (raw is IReadOnlyList<string> list)
        {
            return list;
        }

        if (raw is IEnumerable<string> enumerable)
        {
            return [.. enumerable];
        }

        return null;
    }

    internal static bool ContainsRawStackTrace(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        bool hasStackFrame = body.Contains("   at ", StringComparison.Ordinal)
            || body.Contains("\tat ", StringComparison.Ordinal);

        if (!hasStackFrame)
        {
            return false;
        }

        bool hasSourceLine = body.Contains(".cs:line ", StringComparison.OrdinalIgnoreCase);
        bool hasSystemException = body.Contains("System.", StringComparison.Ordinal)
            && body.Contains("Exception:", StringComparison.Ordinal);
        bool hasGenericException = body.Contains("Exception:", StringComparison.Ordinal);

        return hasSourceLine || hasSystemException || hasGenericException;
    }

    private static bool HasJsonOrProblemDetailsContentType(HttpResponseMessage response)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "text/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<Type> DiscoverDbContextTypes(SecurityScenarioContext context)
    {
        HashSet<Type> types = [];

        RegisteredHostServiceCatalog? catalog = context.HostContext.Services.GetService<RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                types.Add(ctxType);
            }
        }

        if (context.HostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? raw)
            && raw is IEnumerable<ServiceDescriptor> descriptors)
        {
            foreach (ServiceDescriptor descriptor in descriptors)
            {
                if (descriptor.IsKeyedService)
                {
                    continue;
                }

                Type st = descriptor.ServiceType;
                if (!st.IsAbstract
                    && !st.IsGenericTypeDefinition
                    && typeof(DbContext).IsAssignableFrom(st)
                    && st != typeof(DbContext))
                {
                    types.Add(st);
                }
            }
        }

        return [.. types];
    }

    private static Dictionary<string, EntityTableSnapshot> CaptureDbSnapshot(
        IServiceProvider rootServices,
        IReadOnlyList<Type> dbContextTypes,
        ILogger effectiveLogger,
        MuonroiSecurityTestOptions effectiveOptions)
    {
        Dictionary<string, EntityTableSnapshot> snapshot = new(StringComparer.Ordinal);
        if (DbContextSetGenericMethod is null)
        {
            return snapshot;
        }

        using IServiceScope scope = rootServices.CreateScope();

        foreach (Type dbContextType in dbContextTypes)
        {
            DbContext? dbContext;
            try
            {
                dbContext = scope.ServiceProvider.GetService(dbContextType) as DbContext;
            }
            catch (Exception ex)
            {
                effectiveLogger.LogDebug(
                    ex,
                    "[InsideOutDifferentialOracle] Could not resolve DbContext '{DbContextType}' for snapshot: {Message}",
                    dbContextType.FullName,
                    ex.Message);
                continue;
            }

            if (dbContext is null)
            {
                continue;
            }

            foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
            {
                Type clrType = entityType.ClrType;
                if (clrType.IsAbstract
                    || clrType.IsValueType
                    || entityType.IsOwned()
                    || typeof(IDictionary<string, object>).IsAssignableFrom(clrType)
                    || IsPassiveObservabilityEntity(clrType.Name, entityType.GetTableName(), effectiveOptions))
                {
                    continue;
                }

                string tableKey = $"{dbContextType.Name}.{clrType.Name}";

                try
                {
                    object? query = DbContextSetGenericMethod.MakeGenericMethod(clrType).Invoke(dbContext, null);
                    if (query is null)
                    {
                        continue;
                    }

                    if (AsNoTrackingGenericMethod is not null)
                    {
                        query = AsNoTrackingGenericMethod.MakeGenericMethod(clrType).Invoke(null, [query]) ?? query;
                    }

                    if (IgnoreQueryFiltersGenericMethod is not null)
                    {
                        query = IgnoreQueryFiltersGenericMethod.MakeGenericMethod(clrType).Invoke(null, [query]) ?? query;
                    }

                    if (query is not IEnumerable rows)
                    {
                        continue;
                    }

                    IProperty[] scalarProperties = entityType.GetProperties()
                        .OrderBy(static p => p.Name, StringComparer.Ordinal)
                        .ToArray();

                    List<string> rowFingerprints = [];
                    foreach (object? row in rows)
                    {
                        if (row is null)
                        {
                            continue;
                        }

                        rowFingerprints.Add(BuildRowFingerprint(row, scalarProperties));
                    }

                    rowFingerprints.Sort(StringComparer.Ordinal);
                    snapshot[tableKey] = new EntityTableSnapshot(
                        rowFingerprints.Count,
                        string.Join("\n", rowFingerprints));
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[InsideOutDifferentialOracle] Failed to snapshot entity set '{TableKey}': {Message}",
                        tableKey,
                        ex.Message);
                }
            }
        }

        return snapshot;
    }

    private static string BuildRowFingerprint(object entity, IProperty[] scalarProperties)
    {
        StringBuilder sb = new();
        for (int i = 0; i < scalarProperties.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            IProperty prop = scalarProperties[i];
            sb.Append(prop.Name);
            sb.Append('=');

            PropertyInfo? propInfo = prop.PropertyInfo;
            if (propInfo is not null && propInfo.CanRead)
            {
                object? val = propInfo.GetValue(entity);
                sb.Append(FormatScalarValue(val));
            }
        }

        return sb.ToString();
    }

    private static string FormatScalarValue(object? value)
    {
        return value switch
        {
            null => "<null>",
            byte[] bytes => Convert.ToBase64String(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static List<string> DiffSnapshots(
        Dictionary<string, EntityTableSnapshot> before,
        Dictionary<string, EntityTableSnapshot> after)
    {
        List<string> changes = [];

        foreach ((string tableKey, EntityTableSnapshot beforeState) in before)
        {
            if (!after.TryGetValue(tableKey, out EntityTableSnapshot? afterState))
            {
                continue;
            }

            if (afterState.RowCount != beforeState.RowCount)
            {
                int delta = afterState.RowCount - beforeState.RowCount;
                string direction = delta > 0 ? $"inserted +{delta}" : $"deleted {delta}";
                changes.Add($"{tableKey}: {direction} row(s) ({beforeState.RowCount} -> {afterState.RowCount})");
            }
            else if (!string.Equals(beforeState.Fingerprint, afterState.Fingerprint, StringComparison.Ordinal))
            {
                changes.Add($"{tableKey}: mutated existing row data (count={afterState.RowCount})");
            }
        }

        return changes;
    }

    private static async Task<HttpRequestMessage> CreateRequestAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context
            .CreateAuthenticatedRequestAsync(
                method,
                probeUrl,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                jsonBody,
                cancellationToken)
            .ConfigureAwait(false);

        if (request is not null)
        {
            return request;
        }

        HttpRequestMessage fallback = new(method, probeUrl);
        if (jsonBody is not null)
        {
            fallback.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return fallback;
    }

    private static string BuildProbeUrl(MApiSecurityEndpointNode endpoint, bool useNonExistentId)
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

            if (useNonExistentId)
            {
                if (constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                    || constraint.Contains("long", StringComparison.OrdinalIgnoreCase)
                    || (paramType is not null && (paramType.Contains("Int32", StringComparison.OrdinalIgnoreCase)
                        || paramType.Contains("Int64", StringComparison.OrdinalIgnoreCase))))
                {
                    return "999999999";
                }

                if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                    || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
                {
                    return "false";
                }

                return NonExistentGuidId;
            }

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

    private static bool IsSignalRHubRoute(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = routeTemplate.Trim();
        return normalized.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("hubs/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/negotiate", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPassiveObservabilityEntity(
        string clrTypeName,
        string? tableName,
        MuonroiSecurityTestOptions effectiveOptions)
    {
        // Wave 15: a GET that only appends to a durable log/audit journal (SystemLogs,
        // AuditLogs, Journal*, RequestLog*, ...) is not a safe-method side effect. Use the
        // shared classifier on both the CLR entity name and the mapped table name instead of
        // the previous exact-name observability list, which missed SystemLogs entirely.
        // QA wave15 C3: a SubstantiveWriteTableNames override naming EITHER the CLR type or
        // the mapped table wins over a passive-pattern match on the other name (CLR
        // JournalEntry -> table JournalEntries, override ["JournalEntries"] = substantive).
        if (PassiveWriteTableClassifier.IsForcedSubstantive(
                clrTypeName, effectiveOptions.SubstantiveWriteTableNames)
            || PassiveWriteTableClassifier.IsForcedSubstantive(
                tableName, effectiveOptions.SubstantiveWriteTableNames))
        {
            return false;
        }

        return PassiveWriteTableClassifier.IsPassiveTable(
                clrTypeName,
                effectiveOptions.AdditionalPassiveWriteTablePatterns,
                effectiveOptions.SubstantiveWriteTableNames)
            || PassiveWriteTableClassifier.IsPassiveTable(
                tableName,
                effectiveOptions.AdditionalPassiveWriteTablePatterns,
                effectiveOptions.SubstantiveWriteTableNames);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }

    private sealed record EntityTableSnapshot(int RowCount, string Fingerprint);
}
