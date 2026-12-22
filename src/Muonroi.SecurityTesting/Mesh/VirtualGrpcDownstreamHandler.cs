using System.Net.Http.Headers;

namespace Muonroi.SecurityTesting.Mesh;

/// <summary>
/// Configurable gRPC HTTP/2 fault and response modes simulated by <see cref="VirtualGrpcDownstreamHandler"/>.
/// Standard gRPC status codes match <c>Grpc.Core.StatusCode</c> without requiring any third-party gRPC NuGet dependency.
/// </summary>
public enum VirtualGrpcFaultMode
{
    /// <summary>Returns HTTP 200 OK with a valid 5-byte length-prefixed empty Protobuf frame and <c>grpc-status: 0</c>.</summary>
    HealthyEmptyProtobuf = 0,

    /// <summary>Returns gRPC <c>UNAVAILABLE</c> (<c>grpc-status: 14</c>) simulating a downstream gRPC service outage.</summary>
    Unavailable = 1,

    /// <summary>Returns gRPC <c>DEADLINE_EXCEEDED</c> (<c>grpc-status: 4</c>) simulating a gRPC call timeout.</summary>
    DeadlineExceeded = 2,

    /// <summary>Returns gRPC <c>PERMISSION_DENIED</c> (<c>grpc-status: 7</c>).</summary>
    PermissionDenied = 3,

    /// <summary>Returns gRPC <c>UNAUTHENTICATED</c> (<c>grpc-status: 16</c>).</summary>
    Unauthenticated = 4,

    /// <summary>Returns gRPC <c>INTERNAL</c> (<c>grpc-status: 13</c>) simulating a downstream backend crash.</summary>
    InternalError = 5,

    /// <summary>Returns a truncated/corrupted gRPC length-prefixed frame to test protobuf deserialization resilience.</summary>
    CorruptedFrame = 6
}

/// <summary>
/// Immutable forensic record of an outbound HTTP/2 gRPC call intercepted by <see cref="VirtualGrpcDownstreamHandler"/>,
/// capturing service/method path and propagated security metadata headers (for <c>MSEC305</c> Confused Deputy auditing).
/// </summary>
/// <param name="RequestUri">Full request URI (for example <c>http://127.0.0.1:5101/TCIS.ePort.Authenticate.Services.v1.Auth/VerifyToken</c>).</param>
/// <param name="GrpcPath">Normalized gRPC service/method path (<c>/package.Service/Method</c>).</param>
/// <param name="ContentType">Request <c>Content-Type</c> header value.</param>
/// <param name="Headers">Snapshot of outbound HTTP/gRPC metadata headers sent to the downstream service.</param>
/// <param name="TimestampUtc">UTC timestamp when the gRPC call was intercepted.</param>
public sealed record CapturedGrpcCallRecord(
    Uri RequestUri,
    string GrpcPath,
    string? ContentType,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Zero-dependency HTTP/2 <see cref="DelegatingHandler"/> that intercepts outbound <c>application/grpc</c> calls
/// (from <c>Grpc.Net.Client</c> / <c>GrpcClientFactory</c>), records outbound metadata headers for Confused Deputy
/// verification (<c>MSEC305</c>), and serves deterministic healthy empty protobuf frames, custom protobuf payloads,
/// or gRPC chaos faults (<see cref="VirtualGrpcFaultMode"/> for <c>MSEC306</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class VirtualGrpcDownstreamHandler : DelegatingHandler
{
    private static readonly byte[] EmptyGrpcProtobufFrame = [0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] CorruptedGrpcFrame = [0x00, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFE];

    private readonly object _sync = new();
    private readonly List<CapturedGrpcCallRecord> _capturedCalls = [];
    private readonly string? _targetHostOrPrefix;
    private readonly bool _isUriPrefix;

    /// <summary>
    /// Initializes a new instance of the <see cref="VirtualGrpcDownstreamHandler"/> class.
    /// </summary>
    /// <param name="targetHostOrPrefix">
    /// Optional host name or URI prefix to restrict interception (for example <c>auth.grpc.local</c>).
    /// When <see langword="null"/> or empty, intercepts every outbound request with <c>Content-Type: application/grpc*</c>.
    /// </param>
    /// <param name="initialMode">Initial gRPC response or fault mode. Defaults to <see cref="VirtualGrpcFaultMode.HealthyEmptyProtobuf"/>.</param>
    public VirtualGrpcDownstreamHandler(
        string? targetHostOrPrefix = null,
        VirtualGrpcFaultMode initialMode = VirtualGrpcFaultMode.HealthyEmptyProtobuf)
    {
        if (!string.IsNullOrWhiteSpace(targetHostOrPrefix))
        {
            string trimmed = targetHostOrPrefix.Trim();
            _isUriPrefix = trimmed.Contains("://", StringComparison.Ordinal);
            _targetHostOrPrefix = _isUriPrefix ? trimmed.TrimEnd('/') : trimmed;
        }

        Mode = initialMode;
    }

    /// <summary>Gets or sets the active gRPC fault or healthy response mode.</summary>
    public VirtualGrpcFaultMode Mode { get; set; }

    /// <summary>
    /// Gets or sets an optional custom responder invoked in <see cref="VirtualGrpcFaultMode.HealthyEmptyProtobuf"/> mode
    /// that receives the <see cref="CapturedGrpcCallRecord"/> and returns raw unframed Protobuf message bytes
    /// (automatically wrapped in a 5-byte gRPC uncompressed frame). Return <see langword="null"/> to fall back to the empty frame.
    /// </summary>
    public Func<CapturedGrpcCallRecord, byte[]?>? CustomProtobufResponder { get; set; }

    /// <summary>Gets a chronological snapshot of every intercepted outbound gRPC call and its metadata headers.</summary>
    public IReadOnlyList<CapturedGrpcCallRecord> CapturedCalls
    {
        get
        {
            lock (_sync)
            {
                return [.. _capturedCalls];
            }
        }
    }

    /// <summary>Clears all recorded <see cref="CapturedCalls"/>.</summary>
    public void ResetCapturedCalls()
    {
        lock (_sync)
        {
            _capturedCalls.Clear();
        }
    }

    /// <summary>
    /// Determines whether <paramref name="request"/> is a matching gRPC call for this virtual downstream handler.
    /// </summary>
    /// <param name="request">The outbound HTTP request.</param>
    /// <returns><see langword="true"/> when this handler should intercept the request; otherwise <see langword="false"/>.</returns>
    public bool Matches(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? mediaType = request.Content?.Headers.ContentType?.MediaType;
        bool isGrpcContentType = !string.IsNullOrWhiteSpace(mediaType)
            && mediaType.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(_targetHostOrPrefix))
        {
            return isGrpcContentType;
        }

        Uri? uri = request.RequestUri;
        if (uri is null)
        {
            return false;
        }

        if (_isUriPrefix)
        {
            string candidate = uri.AbsoluteUri;
            if (!candidate.StartsWith(_targetHostOrPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (candidate.Length == _targetHostOrPrefix.Length)
            {
                return true;
            }

            char boundary = candidate[_targetHostOrPrefix.Length];
            return boundary is '/' or '?' or '#' or ':';
        }

        return string.Equals(uri.Host, _targetHostOrPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates a fresh per-pipeline <see cref="DelegatingHandler"/> adapter delegating to this shared controller
    /// so <see cref="IHttpClientFactory"/> pipelines never share a mutable <see cref="DelegatingHandler.InnerHandler"/>.
    /// </summary>
    internal DelegatingHandler CreatePipelineAdapter() => new PipelineAdapter(this);

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Matches(request))
        {
            return Task.FromResult(BuildGrpcResponse(request));
        }

        if (InnerHandler is not null)
        {
            return base.SendAsync(request, cancellationToken);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            RequestMessage = request,
            ReasonPhrase = "Unmatched virtual gRPC downstream request with no inner handler"
        });
    }

    internal HttpResponseMessage BuildGrpcResponse(HttpRequestMessage request)
    {
        CapturedGrpcCallRecord record = CaptureRecord(request);
        lock (_sync)
        {
            _capturedCalls.Add(record);
        }

        return Mode switch
        {
            VirtualGrpcFaultMode.HealthyEmptyProtobuf => CreateHealthyResponse(request, record),
            VirtualGrpcFaultMode.Unavailable => CreateGrpcErrorResponse(request, grpcStatusCode: 14, "Virtual gRPC downstream unavailable"),
            VirtualGrpcFaultMode.DeadlineExceeded => CreateGrpcErrorResponse(request, grpcStatusCode: 4, "Virtual gRPC downstream deadline exceeded"),
            VirtualGrpcFaultMode.PermissionDenied => CreateGrpcErrorResponse(request, grpcStatusCode: 7, "Virtual gRPC permission denied"),
            VirtualGrpcFaultMode.Unauthenticated => CreateGrpcErrorResponse(request, grpcStatusCode: 16, "Virtual gRPC unauthenticated"),
            VirtualGrpcFaultMode.InternalError => CreateGrpcErrorResponse(request, grpcStatusCode: 13, "Virtual gRPC internal error"),
            VirtualGrpcFaultMode.CorruptedFrame => CreateCorruptedFrameResponse(request),
            _ => CreateHealthyResponse(request, record)
        };
    }

    private HttpResponseMessage CreateHealthyResponse(HttpRequestMessage request, CapturedGrpcCallRecord record)
    {
        byte[]? customMessage = CustomProtobufResponder?.Invoke(record);
        byte[] frame = customMessage is null ? EmptyGrpcProtobufFrame : WrapGrpcLengthPrefixedFrame(customMessage);

        HttpResponseMessage response = new(HttpStatusCode.OK)
        {
            Version = HttpVersion.Version20,
            RequestMessage = request,
            Content = new ByteArrayContent(frame)
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        // Per the gRPC over HTTP/2 wire specification, grpc-status MUST be placed in TrailingHeaders
        // (never initial response Headers) when a length-prefixed protobuf message body is present;
        // otherwise Grpc.Net.Client treats the response as Trailers-Only and skips reading the body.
        response.TrailingHeaders.TryAddWithoutValidation("grpc-status", "0");
        return response;
    }

    private static HttpResponseMessage CreateGrpcErrorResponse(
        HttpRequestMessage request,
        int grpcStatusCode,
        string grpcMessage)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK)
        {
            Version = HttpVersion.Version20,
            RequestMessage = request,
            Content = new ByteArrayContent([])
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        string codeText = grpcStatusCode.ToString(CultureInfo.InvariantCulture);
        string encodedMsg = Uri.EscapeDataString(grpcMessage);
        response.Headers.TryAddWithoutValidation("grpc-status", codeText);
        response.Headers.TryAddWithoutValidation("grpc-message", encodedMsg);
        response.TrailingHeaders.TryAddWithoutValidation("grpc-status", codeText);
        response.TrailingHeaders.TryAddWithoutValidation("grpc-message", encodedMsg);
        return response;
    }

    private static HttpResponseMessage CreateCorruptedFrameResponse(HttpRequestMessage request)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK)
        {
            Version = HttpVersion.Version20,
            RequestMessage = request,
            Content = new ByteArrayContent(CorruptedGrpcFrame)
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        response.TrailingHeaders.TryAddWithoutValidation("grpc-status", "0");
        return response;
    }

    /// <summary>
    /// Wraps raw protobuf payload bytes in a standard 5-byte uncompressed gRPC HTTP/2 length-prefixed frame.
    /// </summary>
    public static byte[] WrapGrpcLengthPrefixedFrame(byte[] protobufPayload)
    {
        ArgumentNullException.ThrowIfNull(protobufPayload);

        byte[] frame = new byte[5 + protobufPayload.Length];
        frame[0] = 0; // uncompressed
        int len = protobufPayload.Length;
        frame[1] = (byte)((len >> 24) & 0xFF);
        frame[2] = (byte)((len >> 16) & 0xFF);
        frame[3] = (byte)((len >> 8) & 0xFF);
        frame[4] = (byte)(len & 0xFF);
        Buffer.BlockCopy(protobufPayload, 0, frame, 5, len);
        return frame;
    }

    private static CapturedGrpcCallRecord CaptureRecord(HttpRequestMessage request)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> h in request.Headers)
        {
            headers[h.Key] = string.Join(",", h.Value);
        }

        if (request.Content is not null)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> h in request.Content.Headers)
            {
                headers[h.Key] = string.Join(",", h.Value);
            }
        }

        Uri uri = request.RequestUri ?? new Uri("http://localhost/");
        return new CapturedGrpcCallRecord(
            uri,
            uri.AbsolutePath,
            request.Content?.Headers.ContentType?.MediaType,
            headers,
            DateTimeOffset.UtcNow);
    }

    private sealed class PipelineAdapter(VirtualGrpcDownstreamHandler owner) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (owner.Matches(request))
            {
                return Task.FromResult(owner.BuildGrpcResponse(request));
            }

            if (InnerHandler is not null)
            {
                return base.SendAsync(request, cancellationToken);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                RequestMessage = request,
                ReasonPhrase = "Unmatched virtual gRPC downstream request with no inner handler"
            });
        }
    }
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that attaches a <see cref="VirtualGrpcDownstreamHandler"/>
/// to every <see cref="HttpClient"/> pipeline (including <c>Grpc.Net.ClientFactory</c> clients).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class VirtualGrpcDownstreamHttpFilter(VirtualGrpcDownstreamHandler handler) : IHttpMessageHandlerBuilderFilter
{
    private readonly VirtualGrpcDownstreamHandler _handler = handler ?? throw new ArgumentNullException(nameof(handler));

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, _handler.CreatePipelineAdapter());

            // Grpc.Net.Client's GrpcChannel walks DelegatingHandler.InnerHandler looking for SocketsHttpHandler.
            // When SocketsHttpHandler is visible as the primary handler (the default set by GrpcClientFactory),
            // GrpcChannel picks SocketConnectivitySubchannelTransport and attempts a raw TCP socket connect
            // BEFORE calling SendAsync, bypassing DelegatingHandlers and throwing StatusCode.Unavailable
            // ("Error connecting to subchannel."). Wrapping PrimaryHandler in a non-DelegatingHandler proxy
            // switches GrpcChannel to PassiveSubchannelTransport so outbound gRPC calls flow through SendAsync.
            if (builder.PrimaryHandler is not null
                && builder.PrimaryHandler is not PassivePrimaryHandlerProxy
                && ContainsSocketsHttpHandler(builder.PrimaryHandler))
            {
                builder.PrimaryHandler = new PassivePrimaryHandlerProxy(builder.PrimaryHandler);
            }
        };
    }

    private static bool ContainsSocketsHttpHandler(HttpMessageHandler? handler)
    {
        HttpMessageHandler? current = handler;
        while (current is not null)
        {
            if (current is SocketsHttpHandler)
            {
                return true;
            }

            current = current is DelegatingHandler delegating ? delegating.InnerHandler : null;
        }

        return false;
    }

    /// <summary>
    /// Direct <see cref="HttpMessageHandler"/> proxy (deliberately not a <see cref="DelegatingHandler"/>)
    /// that hides an inner <see cref="SocketsHttpHandler"/> from <c>Grpc.Net.Client</c>'s connectivity probe
    /// while still forwarding non-gRPC calls transparently.
    /// </summary>
    private sealed class PassivePrimaryHandlerProxy(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: true);

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _invoker.Send(request, cancellationToken);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _invoker.SendAsync(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _invoker.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Dependency injection helpers for wiring <see cref="VirtualGrpcDownstreamHandler"/> into an in-process test host.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public static class VirtualGrpcDownstreamServiceCollectionExtensions
{
    /// <summary>
    /// Registers <paramref name="handler"/> and inserts <see cref="VirtualGrpcDownstreamHttpFilter"/> at the head
    /// of <see cref="IHttpMessageHandlerBuilderFilter"/> registrations so outbound gRPC calls are intercepted in-process
    /// ahead of sandbox, SSRF spy, and resilience handlers.
    /// </summary>
    /// <param name="services">Target test service collection.</param>
    /// <param name="handler">Configured virtual gRPC downstream handler.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddVirtualGrpcDownstream(
        this IServiceCollection services,
        VirtualGrpcDownstreamHandler handler)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);

        services.TryAddSingleton(handler);

        // Remove any prior filter descriptor for the exact same handler so re-promoting stays idempotent.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
                && d.ImplementationInstance is VirtualGrpcDownstreamHttpFilter)
            {
                services.RemoveAt(i);
            }
        }

        services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(
            new VirtualGrpcDownstreamHttpFilter(handler)));

        return services;
    }

    /// <summary>
    /// Ensures any registered <see cref="VirtualGrpcDownstreamHttpFilter"/> stays at index 0 of
    /// <see cref="IServiceCollection"/> so <c>DefaultHttpClientFactory</c> (which wraps filters in reverse order)
    /// places <see cref="VirtualGrpcDownstreamHandler"/> outermost ahead of SSRF spy and resilience handlers.
    /// </summary>
    internal static void PromoteVirtualGrpcDownstreamFilterToHead(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        List<ServiceDescriptor> grpcFilters = [];
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
                && (d.ImplementationInstance is VirtualGrpcDownstreamHttpFilter
                    || d.ImplementationType == typeof(VirtualGrpcDownstreamHttpFilter)))
            {
                grpcFilters.Add(d);
                services.RemoveAt(i);
            }
        }

        for (int i = 0; i < grpcFilters.Count; i++)
        {
            services.Insert(0, grpcFilters[i]);
        }
    }
}

/// <summary>
/// Verifies gRPC downstream resilience (<c>MSEC306</c>) and outbound gRPC security metadata propagation
/// (<c>MSEC305</c> Confused Deputy detection) across HTTP-to-gRPC BFF boundaries with zero third-party dependencies.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class VirtualGrpcDownstreamVerifier(ILogger<VirtualGrpcDownstreamVerifier>? logger = null)
{
    private static readonly VirtualGrpcFaultMode[] ChaosModes =
    [
        VirtualGrpcFaultMode.Unavailable,
        VirtualGrpcFaultMode.DeadlineExceeded,
        VirtualGrpcFaultMode.InternalError,
        VirtualGrpcFaultMode.CorruptedFrame
    ];

    private static readonly string[] RawExceptionMarkers =
    [
        "   at ",
        "Grpc.Core.RpcException",
        "Google.Protobuf.InvalidProtocolBufferException",
        "StackTrace",
        "Exception:"
    ];

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger<VirtualGrpcDownstreamVerifier>.Instance;

    /// <summary>
    /// Verifies that an HTTP BFF endpoint propagates the required security metadata header (such as <c>TenantId</c>
    /// or <c>X-Tenant-Id</c>) identically to its downstream gRPC call. Emits <c>MSEC305</c> (<c>CWE-441</c>) when
    /// the BFF drops or mutates the tenant/context header across the HTTP-to-gRPC boundary.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the BFF service under test.</param>
    /// <param name="handler">Active <see cref="VirtualGrpcDownstreamHandler"/> attached to the BFF host.</param>
    /// <param name="method">HTTP method to send to the BFF.</param>
    /// <param name="relativeUri">Relative BFF endpoint URI.</param>
    /// <param name="expectedMetadataHeader">Metadata header name expected on outbound gRPC calls (for example <c>TenantId</c> or <c>X-Tenant-Id</c>).</param>
    /// <param name="expectedMetadataValue">Expected header value (for example <c>tenant-a</c>).</param>
    /// <param name="configureRequest">Optional callback to attach auth tokens, headers, or JSON content to the BFF HTTP request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC305</c> findings (empty when context propagation is intact).</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyConfusedDeputyMetadataAsync(
        HttpClient client,
        VirtualGrpcDownstreamHandler handler,
        HttpMethod method,
        string relativeUri,
        string expectedMetadataHeader,
        string expectedMetadataValue,
        Action<HttpRequestMessage>? configureRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedMetadataHeader);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedMetadataValue);

        handler.ResetCapturedCalls();
        VirtualGrpcFaultMode originalMode = handler.Mode;
        handler.Mode = VirtualGrpcFaultMode.HealthyEmptyProtobuf;

        List<MSecurityFinding> findings = [];
        string endpointId = $"{method.Method} {relativeUri}";

        try
        {
            using HttpRequestMessage request = new(method, relativeUri);
            request.Headers.TryAddWithoutValidation(expectedMetadataHeader, expectedMetadataValue);
            configureRequest?.Invoke(request);

            using HttpResponseMessage response = await client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<CapturedGrpcCallRecord> calls = handler.CapturedCalls;
            foreach (CapturedGrpcCallRecord call in calls)
            {
                bool hasHeader = call.Headers.TryGetValue(expectedMetadataHeader, out string? actualValue);
                if (!hasHeader || !string.Equals(actualValue, expectedMetadataValue, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC305,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-441",
                        EndpointId = endpointId,
                        LocationType = nameof(VirtualGrpcDownstreamVerifier),
                        LocationMember = call.GrpcPath,
                        Message =
                            $"{endpointId}: Confused Deputy across HTTP-to-gRPC boundary — outbound gRPC call '{call.GrpcPath}' " +
                            (hasHeader
                                ? $"mutated '{expectedMetadataHeader}' from '{expectedMetadataValue}' to '{actualValue}'."
                                : $"dropped required security metadata header '{expectedMetadataHeader}'."),
                        Evidence =
                            $"BffStatus=HTTP {(int)response.StatusCode}; GrpcPath={call.GrpcPath}; ExpectedHeader={expectedMetadataHeader}={expectedMetadataValue}; ObservedValue={actualValue ?? "<missing>"}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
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

    /// <summary>
    /// Exercises an HTTP-to-gRPC BFF endpoint against gRPC chaos faults (<c>UNAVAILABLE</c>, <c>DEADLINE_EXCEEDED</c>,
    /// <c>INTERNAL</c>, and <c>CorruptedFrame</c>) and emits <c>MSEC306</c> when the BFF returns an unhandled HTTP <c>500</c>
    /// or leaks raw <c>RpcException</c>/Protobuf stack traces.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the BFF service under test.</param>
    /// <param name="handler">Active <see cref="VirtualGrpcDownstreamHandler"/> attached to the BFF host.</param>
    /// <param name="method">HTTP method to send to the BFF.</param>
    /// <param name="relativeUri">Relative BFF endpoint URI.</param>
    /// <param name="configureRequest">Optional callback to attach auth headers or request body.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC306</c> resilience findings.</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyResilienceAsync(
        HttpClient client,
        VirtualGrpcDownstreamHandler handler,
        HttpMethod method,
        string relativeUri,
        Action<HttpRequestMessage>? configureRequest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);

        VirtualGrpcFaultMode originalMode = handler.Mode;
        List<MSecurityFinding> findings = [];
        string endpointId = $"{method.Method} {relativeUri}";

        try
        {
            foreach (VirtualGrpcFaultMode faultMode in ChaosModes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                handler.Mode = faultMode;

                using HttpRequestMessage request = new(method, relativeUri);
                configureRequest?.Invoke(request);

                try
                {
                    using HttpResponseMessage response = await client
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);

                    string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    int statusCode = (int)response.StatusCode;
                    bool isUnhandled500 = response.StatusCode == HttpStatusCode.InternalServerError;
                    bool leaksTrace = ContainsRawExceptionLeak(body);

                    if (isUnhandled500 || leaksTrace)
                    {
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC306,
                            Severity = MSecuritySeverity.High,
                            OwaspApiCategory = "API10:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpointId,
                            LocationType = nameof(VirtualGrpcDownstreamVerifier),
                            LocationMember = faultMode.ToString(),
                            Message =
                                $"{endpointId}: Downstream gRPC fault '{faultMode}' caused an unhandled HTTP {statusCode} or raw RpcException trace leak instead of graceful degradation.",
                            Evidence =
                                $"GrpcFaultMode={faultMode}; ObservedStatus={statusCode}; LeakedStackTrace={leaksTrace}",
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
                    _logger.LogWarning(
                        ex,
                        "[VirtualGrpcDownstreamVerifier] Endpoint {EndpointId} threw unhandled exception on gRPC fault '{FaultMode}': {Message}",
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
                        LocationType = nameof(VirtualGrpcDownstreamVerifier),
                        LocationMember = faultMode.ToString(),
                        Message =
                            $"{endpointId}: Downstream gRPC fault '{faultMode}' threw unhandled exception ({ex.GetType().Name}) instead of graceful degradation.",
                        Evidence =
                            $"GrpcFaultMode={faultMode}; UnhandledException={ex.GetType().FullName}: {ex.Message}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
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
}
