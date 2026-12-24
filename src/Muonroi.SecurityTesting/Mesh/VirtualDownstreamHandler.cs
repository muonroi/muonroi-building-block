namespace Muonroi.SecurityTesting.Mesh;

/// <summary>
/// Configurable chaos and zero-trust fault modes simulated by <see cref="VirtualDownstreamMessageHandler"/>.
/// </summary>
public enum VirtualDownstreamMode
{
    /// <summary>Returns HTTP 200 OK with the configured healthy JSON payload.</summary>
    Healthy = 0,

    /// <summary>Returns HTTP 503 Service Unavailable simulating an upstream outage.</summary>
    ServiceUnavailable503 = 1,

    /// <summary>Returns HTTP 429 Too Many Requests simulating downstream throttling.</summary>
    TooManyRequests429 = 2,

    /// <summary>Throws <see cref="TaskCanceledException"/> simulating a downstream request timeout.</summary>
    Timeout = 3,

    /// <summary>Returns HTTP 200 OK with malformed JSON (<c>"{broken"</c>) to verify deserialization resilience.</summary>
    MalformedJson = 4,

    /// <summary>Returns HTTP 200 OK with an untrusted script/injection canary payload.</summary>
    UntrustedPayload = 5
}

/// <summary>
/// <see cref="DelegatingHandler"/> that intercepts outbound HTTP requests matching a configured host or URI prefix
/// and serves deterministic healthy responses or zero-trust chaos faults (<see cref="VirtualDownstreamMode"/>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class VirtualDownstreamMessageHandler : DelegatingHandler
{
    private readonly object _sync = new();
    private readonly List<Uri> _interceptedUris = [];
    private readonly bool _isUriPrefix;
    private readonly string _normalizedMatchTarget;

    /// <summary>
    /// Initializes a new instance of the <see cref="VirtualDownstreamMessageHandler"/> class.
    /// </summary>
    /// <param name="targetHostOrPrefix">Host name (for example <c>payments.external</c>) or absolute URI prefix (for example <c>https://payments.external</c>).</param>
    /// <param name="initialMode">Initial fault or response mode. Defaults to <see cref="VirtualDownstreamMode.Healthy"/>.</param>
    /// <param name="healthyJsonResponse">Optional canned JSON returned in <see cref="VirtualDownstreamMode.Healthy"/> mode.</param>
    public VirtualDownstreamMessageHandler(
        string targetHostOrPrefix,
        VirtualDownstreamMode initialMode = VirtualDownstreamMode.Healthy,
        string? healthyJsonResponse = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHostOrPrefix);

        TargetUriPrefix = targetHostOrPrefix.Trim();
        _isUriPrefix = TargetUriPrefix.Contains("://", StringComparison.Ordinal);
        _normalizedMatchTarget = _isUriPrefix
            ? TargetUriPrefix.TrimEnd('/')
            : TargetUriPrefix;
        Mode = initialMode;

        if (!string.IsNullOrWhiteSpace(healthyJsonResponse))
        {
            HealthyJsonResponse = healthyJsonResponse;
        }
    }

    /// <summary>Gets the configured host name or URI prefix matched by this handler.</summary>
    public string TargetUriPrefix { get; }

    /// <summary>Gets or sets the active response or chaos fault mode.</summary>
    public VirtualDownstreamMode Mode { get; set; }

    /// <summary>Gets or sets the JSON payload returned when <see cref="Mode"/> is <see cref="VirtualDownstreamMode.Healthy"/>.</summary>
    public string HealthyJsonResponse { get; set; } = "{\"status\":\"ok\"}";

    /// <summary>Gets or sets the untrusted canary payload returned when <see cref="Mode"/> is <see cref="VirtualDownstreamMode.UntrustedPayload"/>.</summary>
    public string UntrustedCanaryPayload { get; set; } =
        "{\"status\":\"<script>alert('virtual-downstream-canary')</script>\",\"message\":\"'; DROP TABLE AuditLogs; --\"}";

    /// <summary>Gets a chronological snapshot of every downstream URI intercepted by this handler.</summary>
    public IReadOnlyList<Uri> InterceptedUris
    {
        get
        {
            lock (_sync)
            {
                return [.. _interceptedUris];
            }
        }
    }

    /// <summary>
    /// Determines whether <paramref name="requestUri"/> matches <see cref="TargetUriPrefix"/>.
    /// </summary>
    /// <param name="requestUri">The outbound request URI to evaluate.</param>
    /// <returns><see langword="true"/> when the request should be handled virtually; otherwise <see langword="false"/>.</returns>
    public bool Matches(Uri? requestUri)
    {
        if (requestUri is null)
        {
            return false;
        }

        if (_isUriPrefix)
        {
            string candidate = requestUri.AbsoluteUri;
            if (!candidate.StartsWith(_normalizedMatchTarget, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (candidate.Length == _normalizedMatchTarget.Length)
            {
                return true;
            }

            char boundary = candidate[_normalizedMatchTarget.Length];
            return boundary is '/' or '?' or '#' or ':';
        }

        return string.Equals(requestUri.Host, _normalizedMatchTarget, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Clears the recorded <see cref="InterceptedUris"/> list.
    /// </summary>
    public void ResetInterceptedUris()
    {
        lock (_sync)
        {
            _interceptedUris.Clear();
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Matches(request.RequestUri))
        {
            return HandleMatchedRequestAsync(request, cancellationToken);
        }

        if (InnerHandler is not null)
        {
            return base.SendAsync(request, cancellationToken);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            RequestMessage = request,
            ReasonPhrase = "Unmatched virtual downstream request with no inner handler"
        });
    }

    internal Task<HttpResponseMessage> HandleMatchedRequestAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Uri uri = request.RequestUri ?? new Uri("http://virtual-downstream.invalid/");
        lock (_sync)
        {
            _interceptedUris.Add(uri);
        }

        return Mode switch
        {
            VirtualDownstreamMode.Healthy => Task.FromResult(CreateJsonResponse(
                request,
                HttpStatusCode.OK,
                HealthyJsonResponse)),

            VirtualDownstreamMode.ServiceUnavailable503 => Task.FromResult(CreateJsonResponse(
                request,
                HttpStatusCode.ServiceUnavailable,
                "{\"error\":\"downstream_service_unavailable\"}")),

            VirtualDownstreamMode.TooManyRequests429 => Task.FromResult(CreateRateLimitedResponse(request)),

            VirtualDownstreamMode.Timeout => Task.FromException<HttpResponseMessage>(
                new TaskCanceledException($"Simulated virtual downstream timeout calling '{uri}'.")),

            VirtualDownstreamMode.MalformedJson => Task.FromResult(CreateJsonResponse(
                request,
                HttpStatusCode.OK,
                "{broken")),

            VirtualDownstreamMode.UntrustedPayload => Task.FromResult(CreateJsonResponse(
                request,
                HttpStatusCode.OK,
                UntrustedCanaryPayload)),

            _ => Task.FromResult(CreateJsonResponse(
                request,
                HttpStatusCode.OK,
                HealthyJsonResponse))
        };
    }

    internal DelegatingHandler CreatePipelineAdapter() => new VirtualDownstreamPipelineAdapter(this);

    private static HttpResponseMessage CreateJsonResponse(
        HttpRequestMessage request,
        HttpStatusCode statusCode,
        string jsonPayload)
    {
        return new HttpResponseMessage(statusCode)
        {
            RequestMessage = request,
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage CreateRateLimitedResponse(HttpRequestMessage request)
    {
        HttpResponseMessage response = CreateJsonResponse(
            request,
            HttpStatusCode.TooManyRequests,
            "{\"error\":\"downstream_rate_limited\"}");
        response.Headers.TryAddWithoutValidation("Retry-After", "30");
        return response;
    }

    private sealed class VirtualDownstreamPipelineAdapter(
        VirtualDownstreamMessageHandler owner) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (owner.Matches(request.RequestUri))
            {
                return owner.HandleMatchedRequestAsync(request, cancellationToken);
            }

            if (InnerHandler is not null)
            {
                return base.SendAsync(request, cancellationToken);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                RequestMessage = request,
                ReasonPhrase = "Unmatched virtual downstream request with no inner handler"
            });
        }
    }
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that attaches a <see cref="VirtualDownstreamMessageHandler"/>
/// to every <see cref="HttpClient"/> constructed via <see cref="IHttpClientFactory"/> so matching downstream calls
/// can be fault-injected deterministically in-process.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class VirtualDownstreamHttpFilter : IHttpMessageHandlerBuilderFilter
{
    private readonly VirtualDownstreamMessageHandler _handler;

    /// <summary>
    /// Initializes a new instance of the <see cref="VirtualDownstreamHttpFilter"/> class.
    /// </summary>
    /// <param name="handler">Shared virtual downstream handler controlling active fault modes.</param>
    public VirtualDownstreamHttpFilter(VirtualDownstreamMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, _handler.CreatePipelineAdapter());
        };
    }
}

/// <summary>
/// Dependency injection registration helpers for wiring <see cref="VirtualDownstreamHttpFilter"/> into
/// an in-process test host ahead of the default outbound sandbox interceptor.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public static class VirtualDownstreamServiceCollectionExtensions
{
    /// <summary>
    /// Registers <paramref name="handler"/> and inserts <see cref="VirtualDownstreamHttpFilter"/> at the head of
    /// <see cref="IHttpMessageHandlerBuilderFilter"/> registrations so matching downstream URIs are fault-injected
    /// before unmatched external URIs fall through to the outbound sandbox interceptor.
    /// </summary>
    /// <param name="services">Target test service collection.</param>
    /// <param name="handler">Configured virtual downstream message handler.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddVirtualDownstream(
        this IServiceCollection services,
        VirtualDownstreamMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);

        services.TryAddSingleton(handler);
        services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(
            new VirtualDownstreamHttpFilter(handler)));

        return services;
    }
}

/// <summary>
/// Exercises an ASP.NET Core service against zero-trust downstream chaos faults
/// (<see cref="VirtualDownstreamMode.ServiceUnavailable503"/>, <see cref="VirtualDownstreamMode.Timeout"/>,
/// and <see cref="VirtualDownstreamMode.MalformedJson"/>) and emits <c>MSEC306</c> when the service responds
/// with an unhandled HTTP <c>500</c> or exposes raw exception stack traces instead of degrading gracefully.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class VirtualDownstreamResilienceVerifier
{
    private static readonly VirtualDownstreamMode[] ChaosModes =
    [
        VirtualDownstreamMode.ServiceUnavailable503,
        VirtualDownstreamMode.Timeout,
        VirtualDownstreamMode.MalformedJson
    ];

    private static readonly string[] RawExceptionMarkers =
    [
        "   at ",
        "System.Net.Http.HttpRequestException",
        "System.Text.Json.JsonReaderException",
        "System.Text.Json.JsonException",
        "System.Threading.Tasks.TaskCanceledException",
        "StackTrace",
        "Exception:"
    ];

    private readonly ILogger<VirtualDownstreamResilienceVerifier> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="VirtualDownstreamResilienceVerifier"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public VirtualDownstreamResilienceVerifier(ILogger<VirtualDownstreamResilienceVerifier>? logger = null)
    {
        _logger = logger ?? NullLogger<VirtualDownstreamResilienceVerifier>.Instance;
    }

    /// <summary>
    /// Probes <paramref name="relativeUri"/> across downstream <c>503</c>, timeout, and malformed JSON fault modes.
    /// Emits <see cref="MSecuritySeverity.High"/> <c>MSEC306</c> (<c>API10:2023</c>, <c>A10:2025</c>, <c>CWE-755</c>)
    /// whenever the target service returns HTTP <c>500</c>, throws an unhandled pipeline exception, or leaks raw stack traces.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the service under test.</param>
    /// <param name="handler">Active <see cref="VirtualDownstreamMessageHandler"/> attached to the service under test.</param>
    /// <param name="method">HTTP method to invoke on the service under test.</param>
    /// <param name="relativeUri">Relative endpoint URI on the service under test.</param>
    /// <param name="jsonBody">Optional JSON request payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC306</c> resilience findings, or an empty list when all faults degrade gracefully.</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyAsync(
        HttpClient client,
        VirtualDownstreamMessageHandler handler,
        HttpMethod method,
        string relativeUri,
        string? jsonBody = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);

        VirtualDownstreamMode originalMode = handler.Mode;
        List<MSecurityFinding> findings = [];
        string endpointId = $"{method.Method} {relativeUri}";

        try
        {
            foreach (VirtualDownstreamMode faultMode in ChaosModes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                handler.Mode = faultMode;

                using HttpRequestMessage request = new(method, relativeUri);
                if (jsonBody is not null)
                {
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                }

                try
                {
                    using HttpResponseMessage response = await client
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);

                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    int statusCode = (int)response.StatusCode;
                    bool isUnhandled500 = response.StatusCode == HttpStatusCode.InternalServerError;
                    bool leaksRawException = ContainsRawExceptionLeak(responseBody);

                    if (isUnhandled500 || leaksRawException)
                    {
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC306,
                            Severity = MSecuritySeverity.High,
                            OwaspApiCategory = "API10:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpointId,
                            LocationType = nameof(VirtualDownstreamResilienceVerifier),
                            LocationMember = faultMode.ToString(),
                            Message =
                                $"{endpointId}: Downstream fault '{faultMode}' against '{handler.TargetUriPrefix}' caused an unhandled HTTP {statusCode} or raw exception trace leak instead of graceful degradation (502/503/504/422 or fallback 200).",
                            Evidence =
                                $"DownstreamFaultMode={faultMode}; DownstreamPrefix={handler.TargetUriPrefix}; ObservedStatus={statusCode}; LeakedStackTrace={leaksRawException}; ResponseExcerpt={Truncate(responseBody, 240)}",
                            IsRuntimeFinding = true
                        });
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "[VirtualDownstreamResilienceVerifier] Endpoint {EndpointId} threw unhandled exception during downstream fault '{FaultMode}': {Message}",
                        endpointId,
                        faultMode,
                        ex.Message);

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC306,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API10:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-755",
                        EndpointId = endpointId,
                        LocationType = nameof(VirtualDownstreamResilienceVerifier),
                        LocationMember = faultMode.ToString(),
                        Message =
                            $"{endpointId}: Downstream fault '{faultMode}' against '{handler.TargetUriPrefix}' caused an unhandled server exception ({ex.GetType().Name}) instead of graceful degradation (502/503/504/422 or fallback 200).",
                        Evidence =
                            $"DownstreamFaultMode={faultMode}; DownstreamPrefix={handler.TargetUriPrefix}; UnhandledException={ex.GetType().FullName}: {Truncate(ex.Message, 200)}",
                        IsRuntimeFinding = true
                    });
                }
            }
        }
        finally
        {
            handler.Mode = originalMode;
        }

        return findings;
    }

    private static bool ContainsRawExceptionLeak(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (string marker in RawExceptionMarkers)
        {
            if (body.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }
}
