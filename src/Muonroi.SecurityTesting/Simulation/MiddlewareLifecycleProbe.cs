using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Per-request ASP.NET Core middleware pipeline observation captured by <c>MiddlewareLifecycleStartupFilter</c>
/// when deep runtime simulation is active.
/// </summary>
/// <param name="Method">HTTP method of the observed request.</param>
/// <param name="Path">Request path.</param>
/// <param name="StatusCode">Final HTTP status code emitted by the pipeline.</param>
/// <param name="DownstreamExceptionType">CLR full name of any exception thrown by downstream middleware or endpoints, if any.</param>
/// <param name="DownstreamExceptionMessage">Message of the downstream exception, if any.</param>
/// <param name="ExceptionEscaped">Whether the exception escaped unhandled out of the pipeline.</param>
/// <param name="ExceptionSwallowedToOk">Whether a downstream exception was swallowed by an outer middleware and converted to HTTP <c>200 OK</c>.</param>
/// <param name="ResponseHeaders">Snapshot of final HTTP response headers.</param>
/// <param name="ObservedAtUtc">UTC timestamp when the request completed.</param>
/// <param name="ProbeId">Optional correlation identifier stamped via <c>X-Muonroi-Probe-Id</c> or <c>HttpContext.TraceIdentifier</c>.</param>
/// <param name="TraceId">Optional W3C <see cref="Activity.TraceId"/> matching structured application logs (<c>trace.id</c>).</param>
public sealed record MiddlewareLifecycleObservation(
    string Method,
    string Path,
    int StatusCode,
    string? DownstreamExceptionType,
    string? DownstreamExceptionMessage,
    bool ExceptionEscaped,
    bool ExceptionSwallowedToOk,
    IReadOnlyDictionary<string, string> ResponseHeaders,
    DateTimeOffset ObservedAtUtc,
    string? ProbeId = null,
    string? TraceId = null);

/// <summary>
/// <see cref="IStartupFilter"/> registered when <c>MuonroiSecurityTestOptions.EnableDeepRuntimeSimulation</c> is enabled.
/// Wraps every middleware component in the application pipeline to capture downstream exceptions, final status codes,
/// and response headers into <see cref="ISecurityTestHostContext.Properties"/> under
/// <see cref="MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
internal sealed class MiddlewareLifecycleStartupFilter : IStartupFilter
{
    private readonly ThreadSafeSandboxList<MiddlewareLifecycleObservation> _observations;

    internal MiddlewareLifecycleStartupFilter(ThreadSafeSandboxList<MiddlewareLifecycleObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        _observations = observations;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return app =>
        {
            app.Use(async (httpContext, outerNext) =>
            {
                MiddlewareRequestObservationTracker tracker = new();
                httpContext.Items[MiddlewareRequestObservationTracker.ItemKey] = tracker;
                string? probeId = httpContext.Request.Headers.TryGetValue(MiddlewareLifecycleProbe.ProbeIdHeaderName, out Microsoft.Extensions.Primitives.StringValues rawProbeId)
                    && !string.IsNullOrWhiteSpace(rawProbeId.ToString())
                        ? rawProbeId.ToString().Trim()
                        : httpContext.TraceIdentifier;
                if (!string.IsNullOrWhiteSpace(probeId))
                {
                    httpContext.TraceIdentifier = probeId;
                }

                string? traceId = Activity.Current?.TraceId.ToString();

                try
                {
                    await outerNext().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !httpContext.RequestAborted.IsCancellationRequested)
                {
                    tracker.RecordException(ex);
                    tracker.ExceptionEscaped = true;
                    throw;
                }
                finally
                {
                    if (string.IsNullOrEmpty(tracker.DownstreamExceptionType))
                    {
                        Exception? handledError = httpContext.Features.Get<IExceptionHandlerFeature>()?.Error
                            ?? httpContext.Features.Get<IExceptionHandlerPathFeature>()?.Error;
                        if (handledError is not null)
                        {
                            tracker.RecordException(handledError);
                        }
                    }

                    traceId ??= Activity.Current?.TraceId.ToString();
                    int finalStatusCode = httpContext.Response.StatusCode;
                    bool swallowedToOk = !string.IsNullOrEmpty(tracker.DownstreamExceptionType)
                        && !tracker.ExceptionEscaped
                        && finalStatusCode == StatusCodes.Status200OK;

                    Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in httpContext.Response.Headers)
                    {
                        headers[header.Key] = header.Value.ToString();
                    }

                    _observations.Add(new MiddlewareLifecycleObservation(
                        httpContext.Request.Method,
                        httpContext.Request.Path.Value ?? "/",
                        finalStatusCode,
                        tracker.DownstreamExceptionType,
                        tracker.DownstreamExceptionMessage,
                        tracker.ExceptionEscaped,
                        swallowedToOk,
                        headers,
                        DateTimeOffset.UtcNow,
                        probeId,
                        traceId));
                }
            });

            ObservingApplicationBuilder observingApp = new(app);
            next(observingApp);
        };
    }

    private sealed class MiddlewareRequestObservationTracker
    {
        internal const string ItemKey = "__Muonroi.SecurityTesting.MiddlewareRequestTracker";

        public string? DownstreamExceptionType { get; private set; }

        public string? DownstreamExceptionMessage { get; private set; }

        public bool ExceptionEscaped { get; set; }

        public void RecordException(Exception exception)
        {
            if (string.IsNullOrEmpty(DownstreamExceptionType))
            {
                DownstreamExceptionType = exception.GetType().FullName ?? exception.GetType().Name;
                string msg = exception.Message ?? string.Empty;
                if (exception.InnerException is not null)
                {
                    msg = $"{msg} [Inner: {exception.InnerException.GetType().Name}: {exception.InnerException.Message}]";
                }

                DownstreamExceptionMessage = msg.Length <= 280 ? msg : msg[..280] + "...";
            }
        }

        public static void RecordDownstreamException(HttpContext context, Exception exception)
        {
            if (context.Items.TryGetValue(ItemKey, out object? raw)
                && raw is MiddlewareRequestObservationTracker tracker)
            {
                tracker.RecordException(exception);
            }
        }
    }

    private sealed class ObservingApplicationBuilder(IApplicationBuilder inner) : IApplicationBuilder
    {
        public IServiceProvider ApplicationServices
        {
            get => inner.ApplicationServices;
            set => inner.ApplicationServices = value;
        }

        public IFeatureCollection ServerFeatures => inner.ServerFeatures;

        public IDictionary<string, object?> Properties => inner.Properties;

        public RequestDelegate Build() => inner.Build();

        public IApplicationBuilder New() => new ObservingApplicationBuilder(inner.New());

        public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware)
        {
            ArgumentNullException.ThrowIfNull(middleware);

            return inner.Use(next =>
            {
                RequestDelegate component = middleware(next);
                return async httpContext =>
                {
                    try
                    {
                        await component(httpContext).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !httpContext.RequestAborted.IsCancellationRequested)
                    {
                        MiddlewareRequestObservationTracker.RecordDownstreamException(httpContext, ex);
                        throw;
                    }
                };
            });
        }
    }
}

/// <summary>
/// Deep runtime simulation module (<c>MSEC302</c>) that verifies ASP.NET Core middleware pipeline integrity:
/// detects swallowed downstream exceptions converted to HTTP <c>200 OK</c> (<c>CWE-390</c>) and
/// concurrent cross-request tenant/context bleed (<c>CWE-362</c> / <c>CWE-200</c>).
/// </summary>
/// <param name="logger">Optional structured logger.</param>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class MiddlewareLifecycleProbe(ILogger<MiddlewareLifecycleProbe>? logger = null) : ISecurityDeepSimulationModule
{
    /// <summary>
    /// Property bag key under <see cref="ISecurityTestHostContext.Properties"/> storing recorded
    /// <see cref="IReadOnlyList{T}"/> of <see cref="MiddlewareLifecycleObservation"/> entries.
    /// </summary>
    public const string MiddlewareObservationsPropertyKey = "Muonroi.SecurityTesting.MiddlewareObservations";

    /// <summary>
    /// Correlation HTTP request header stamped on deep-simulation probes so each finding maps 1-to-1
    /// to its server-side exception observation and application log entry.
    /// </summary>
    public const string ProbeIdHeaderName = "X-Muonroi-Probe-Id";

    internal static string CreateProbeId() => $"msec-{Guid.NewGuid():N}"[..13];

    internal static string? TryFindProbeException(ISecurityTestHostContext hostContext, string? probeId)
    {
        if (string.IsNullOrWhiteSpace(probeId)
            || !hostContext.Properties.TryGetValue(MiddlewareObservationsPropertyKey, out object? raw)
            || raw is not IReadOnlyList<MiddlewareLifecycleObservation> observations)
        {
            return null;
        }

        for (int i = observations.Count - 1; i >= 0; i--)
        {
            MiddlewareLifecycleObservation obs = observations[i];
            if (string.Equals(obs.ProbeId, probeId, StringComparison.OrdinalIgnoreCase))
            {
                List<string> parts = [];
                if (!string.IsNullOrWhiteSpace(obs.TraceId))
                {
                    parts.Add($"TraceId={obs.TraceId}");
                }

                if (!string.IsNullOrWhiteSpace(obs.DownstreamExceptionType))
                {
                    string shortType = obs.DownstreamExceptionType.Contains('.')
                        ? obs.DownstreamExceptionType[(obs.DownstreamExceptionType.LastIndexOf('.') + 1)..]
                        : obs.DownstreamExceptionType;
                    string exDetail = string.IsNullOrWhiteSpace(obs.DownstreamExceptionMessage)
                        ? shortType
                        : $"{shortType}: {obs.DownstreamExceptionMessage}";
                    parts.Add($"ServerException={exDetail}");
                }

                return parts.Count > 0 ? string.Join("; ", parts) : null;
            }
        }

        return null;
    }

    private const int MaxConcurrentBleedEndpoints = 3;
    private const int ConcurrentBleedRoundsPerEndpoint = 4;

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    /// <inheritdoc />
    public string Name => nameof(MiddlewareLifecycleProbe);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<MiddlewareLifecycleProbe>>()
            ?? (ILogger)NullLogger<MiddlewareLifecycleProbe>.Instance;

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        // 1. Concurrent Cross-Request Context Bleed Check (up to 3 GET endpoints).
        // Also exercises endpoints so any middleware-swallowed exceptions are recorded in MiddlewareObservations.
        probesExecuted += await ProbeConcurrentCrossRequestBleedAsync(
                context,
                findings,
                effectiveLogger,
                cancellationToken)
            .ConfigureAwait(false);

        // 2. Ensure remaining GET endpoints (beyond the first 3) have been exercised at least once
        // if not yet observed so swallowed-exception middleware defects are reliably detected.
        probesExecuted += await ExerciseUnobservedGetEndpointsAsync(
                context,
                effectiveLogger,
                cancellationToken)
            .ConfigureAwait(false);

        // 3. Swallowed Exception Check over all recorded MiddlewareObservations.
        probesExecuted += InspectSwallowedExceptionObservations(context, findings, effectiveLogger);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            FlowChainsExecuted = 0
        };
    }

    private static async Task<int> ProbeConcurrentCrossRequestBleedAsync(
        SecurityScenarioContext context,
        List<MSecurityFinding> findings,
        ILogger effectiveLogger,
        CancellationToken cancellationToken)
    {
        int probesExecuted = 0;

        bool canDetectTenantBleed = !string.IsNullOrWhiteSpace(context.TenantAId)
            && !string.IsNullOrWhiteSpace(context.TenantBId)
            && !string.Equals(context.TenantAId, context.TenantBId, StringComparison.OrdinalIgnoreCase)
            && !context.TenantAId.Contains(context.TenantBId, StringComparison.OrdinalIgnoreCase)
            && !context.TenantBId.Contains(context.TenantAId, StringComparison.OrdinalIgnoreCase);

        List<MApiSecurityEndpointNode> getEndpoints = context.Graph.Endpoints
            .Where(static e => string.Equals(e.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            .Take(MaxConcurrentBleedEndpoints)
            .ToList();

        foreach (MApiSecurityEndpointNode endpoint in getEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string probeUrl = BuildProbeUrl(endpoint);
            bool bleedDetectedForEndpoint = false;

            for (int round = 1; round <= ConcurrentBleedRoundsPerEndpoint && !bleedDetectedForEndpoint; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    using HttpRequestMessage requestA = await CreateTenantGetRequestAsync(
                            context,
                            endpoint,
                            probeUrl,
                            SecurityPersonaDescriptor.AuthorizedOwner,
                            context.TenantAId,
                            cancellationToken)
                        .ConfigureAwait(false);

                    using HttpRequestMessage requestB = await CreateTenantGetRequestAsync(
                            context,
                            endpoint,
                            probeUrl,
                            SecurityPersonaDescriptor.CrossTenantAttacker,
                            context.TenantBId,
                            cancellationToken)
                        .ConfigureAwait(false);

                    TaskCompletionSource<bool> releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

                    Task<ResponseCapture> taskA = SendSynchronizedAsync(context.Client, requestA, releaseGate.Task, cancellationToken);
                    Task<ResponseCapture> taskB = SendSynchronizedAsync(context.Client, requestB, releaseGate.Task, cancellationToken);

                    releaseGate.SetResult(true);

                    ResponseCapture[] results = await Task.WhenAll(taskA, taskB).ConfigureAwait(false);
                    probesExecuted += 2;

                    if (!canDetectTenantBleed)
                    {
                        continue;
                    }

                    ResponseCapture captureA = results[0];
                    ResponseCapture captureB = results[1];

                    if (TryDetectBleed(captureA, context.TenantBId, out string leakLocationA, out string leakExcerptA))
                    {
                        bleedDetectedForEndpoint = true;
                        findings.Add(CreateContextBleedFinding(
                            endpoint,
                            victimTenant: context.TenantAId,
                            leakedTenant: context.TenantBId,
                            leakLocation: leakLocationA,
                            statusCode: captureA.StatusCode,
                            round: round,
                            excerpt: leakExcerptA));
                    }
                    else if (TryDetectBleed(captureB, context.TenantAId, out string leakLocationB, out string leakExcerptB))
                    {
                        bleedDetectedForEndpoint = true;
                        findings.Add(CreateContextBleedFinding(
                            endpoint,
                            victimTenant: context.TenantBId,
                            leakedTenant: context.TenantAId,
                            leakLocation: leakLocationB,
                            statusCode: captureB.StatusCode,
                            round: round,
                            excerpt: leakExcerptB));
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
                        "[MiddlewareLifecycleProbe] Concurrent context bleed probe failed for {EndpointId} (round {Round}): {Message}",
                        endpoint.EndpointId,
                        round,
                        ex.Message);
                }
            }
        }

        return probesExecuted;
    }

    private static async Task<int> ExerciseUnobservedGetEndpointsAsync(
        SecurityScenarioContext context,
        ILogger effectiveLogger,
        CancellationToken cancellationToken)
    {
        if (!context.HostContext.Properties.TryGetValue(MiddlewareObservationsPropertyKey, out object? rawObs)
            || rawObs is not IEnumerable<MiddlewareLifecycleObservation> existingObs)
        {
            return 0;
        }

        HashSet<string> observedPaths = new(
            existingObs.Select(static o => o.Path),
            StringComparer.OrdinalIgnoreCase);

        int probesExecuted = 0;
        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints
            .Where(static e => string.Equals(e.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            .Skip(MaxConcurrentBleedEndpoints)
            .Take(7))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string probeUrl = BuildProbeUrl(endpoint);
            string pathOnly = probeUrl.Split('?', 2)[0];
            if (observedPaths.Contains(pathOnly))
            {
                continue;
            }

            try
            {
                using HttpRequestMessage request = await CreateTenantGetRequestAsync(
                        context,
                        endpoint,
                        probeUrl,
                        SecurityPersonaDescriptor.AuthorizedOwner,
                        context.TenantAId,
                        cancellationToken)
                    .ConfigureAwait(false);

                using HttpResponseMessage response = await context.Client
                    .SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                probesExecuted++;
                observedPaths.Add(pathOnly);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                effectiveLogger.LogWarning(
                    ex,
                    "[MiddlewareLifecycleProbe] Warm-up GET probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                    endpoint.EndpointId,
                    probeUrl,
                    ex.Message);
            }
        }

        return probesExecuted;
    }

    private static int InspectSwallowedExceptionObservations(
        SecurityScenarioContext context,
        List<MSecurityFinding> findings,
        ILogger effectiveLogger)
    {
        if (!context.HostContext.Properties.TryGetValue(MiddlewareObservationsPropertyKey, out object? rawObservations)
            || rawObservations is not IEnumerable<MiddlewareLifecycleObservation> observations)
        {
            effectiveLogger.LogDebug(
                "[MiddlewareLifecycleProbe] Host property '{PropertyKey}' was not populated; skipping swallowed exception inspection.",
                MiddlewareObservationsPropertyKey);
            return 0;
        }

        int inspected = 0;
        HashSet<string> reportedEndpoints = new(StringComparer.OrdinalIgnoreCase);

        foreach (MiddlewareLifecycleObservation observation in observations.ToList())
        {
            inspected++;

            if (!observation.ExceptionSwallowedToOk)
            {
                continue;
            }

            string endpointId = $"{observation.Method} {observation.Path}";
            if (!reportedEndpoints.Add(endpointId))
            {
                continue;
            }

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC302,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A05:2025",
                CweId = "CWE-390",
                EndpointId = endpointId,
                LocationType = nameof(MiddlewareLifecycleProbe),
                LocationMember = "SwallowedExceptionToOk",
                Message = $"Middleware pipeline swallowed downstream exception '{observation.DownstreamExceptionType}' and returned HTTP 200 OK for '{endpointId}'. Unhandled errors must fail closed with an error status code.",
                Evidence = $"Method={observation.Method}; Path={observation.Path}; FinalStatus={observation.StatusCode}; DownstreamException={observation.DownstreamExceptionType}: {observation.DownstreamExceptionMessage}",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });
        }

        return inspected > 0 ? 1 : 0;
    }

    private static async Task<HttpRequestMessage> CreateTenantGetRequestAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        string probeUrl,
        SecurityPersonaDescriptor persona,
        string tenantId,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context
            .CreateAuthenticatedRequestAsync(
                HttpMethod.Get,
                probeUrl,
                persona,
                endpoint,
                jsonBody: null,
                cancellationToken)
            .ConfigureAwait(false);

        request ??= new HttpRequestMessage(HttpMethod.Get, probeUrl);

        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            _ = request.Headers.Remove("X-Tenant-Id");
            request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantId);
        }

        return request;
    }

    private static async Task<ResponseCapture> SendSynchronizedAsync(
        HttpClient client,
        HttpRequestMessage request,
        Task gate,
        CancellationToken cancellationToken)
    {
        await gate.ConfigureAwait(false);
        using HttpResponseMessage response = await client
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        List<(string Name, string Value)> headers = [];

        foreach (KeyValuePair<string, IEnumerable<string>> h in response.Headers)
        {
            headers.Add((h.Key, string.Join(", ", h.Value)));
        }

        foreach (KeyValuePair<string, IEnumerable<string>> h in response.Content.Headers)
        {
            headers.Add((h.Key, string.Join(", ", h.Value)));
        }

        return new ResponseCapture((int)response.StatusCode, body, headers);
    }

    private static bool TryDetectBleed(
        ResponseCapture capture,
        string foreignTenantId,
        out string leakLocation,
        out string leakExcerpt)
    {
        if (!string.IsNullOrEmpty(capture.Body)
            && capture.Body.Contains(foreignTenantId, StringComparison.OrdinalIgnoreCase))
        {
            leakLocation = "ResponseBody";
            leakExcerpt = Truncate(capture.Body, 200);
            return true;
        }

        foreach ((string headerName, string headerValue) in capture.Headers)
        {
            if (headerValue.Contains(foreignTenantId, StringComparison.OrdinalIgnoreCase))
            {
                leakLocation = $"ResponseHeader:{headerName}";
                leakExcerpt = Truncate($"{headerName}: {headerValue}", 200);
                return true;
            }
        }

        leakLocation = string.Empty;
        leakExcerpt = string.Empty;
        return false;
    }

    private static MSecurityFinding CreateContextBleedFinding(
        MApiSecurityEndpointNode endpoint,
        string victimTenant,
        string leakedTenant,
        string leakLocation,
        int statusCode,
        int round,
        string excerpt)
    {
        return new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC302,
            Severity = MSecuritySeverity.Critical,
            OwaspApiCategory = "API1:2023",
            OwaspTop10Category = "A01:2025",
            CweId = "CWE-362",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName ?? nameof(MiddlewareLifecycleProbe),
            LocationMember = endpoint.Transport.ActionMethodName ?? "ConcurrentTenantContext",
            Message = $"Concurrent cross-request context bleed detected on '{endpoint.EndpointId}': request for '{victimTenant}' received '{leakedTenant}' data in {leakLocation} (CWE-362 / CWE-200). Eliminate mutable shared/static request state in middleware or singleton services.",
            Evidence = $"VictimTenant={victimTenant}; LeakedTenant={leakedTenant}; LeakLocation={leakLocation}; Round={round}; Status=HTTP {statusCode}; Excerpt={excerpt}",
            IsRuntimeFinding = true,
            IsSuppressedByBaseline = false
        };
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

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }

    private sealed record ResponseCapture(
        int StatusCode,
        string Body,
        IReadOnlyList<(string Name, string Value)> Headers);
}
