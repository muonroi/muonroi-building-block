using System.Diagnostics;
using System.Net.Http.Headers;
using Muonroi.SecurityTesting.Simulation;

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
/// <param name="RequestBodyBytes">Optional captured request body bytes (capped at 65,536 bytes) for Protobuf payload inspection.</param>
/// <param name="TraceId">Optional W3C <see cref="Activity.TraceId"/> active when the outbound gRPC call was intercepted.</param>
/// <param name="SequenceNumber">Monotonic process-wide sequence number shared with <see cref="SqlStatementEvidenceRecord.SequenceNumber"/> for deterministic post-read ordering.</param>
/// <param name="AttributedCorrelationId">Probe correlation ID positively attributed from outgoing request headers or the originating probe's async flow; <see langword="null"/> when unattributed (belongs to no probe).</param>
public sealed record CapturedGrpcCallRecord(
    Uri RequestUri,
    string GrpcPath,
    string? ContentType,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset TimestampUtc,
    byte[]? RequestBodyBytes = null,
    string? TraceId = null,
    long SequenceNumber = 0,
    string? AttributedCorrelationId = null);

/// <summary>
/// Zero-dependency HTTP/2 <see cref="DelegatingHandler"/> that intercepts outbound <c>application/grpc</c> calls
/// (from <c>Grpc.Net.Client</c> / <c>GrpcClientFactory</c>), records outbound metadata headers for Confused Deputy
/// verification (<c>MSEC305</c>), and serves deterministic healthy empty protobuf frames, custom protobuf payloads,
/// or gRPC chaos faults (<see cref="VirtualGrpcFaultMode"/> for <c>MSEC306</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class VirtualGrpcDownstreamHandler : DelegatingHandler
{
    private const string DeterministicStubGuid = "11111111-1111-4111-8111-111111111111";
    private const int MaxCapturedRequestBodyBytes = 65536;
    private static readonly byte[] EmptyGrpcProtobufFrame = [0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] CorruptedGrpcFrame = [0x00, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFE];
    private static readonly ConcurrentDictionary<string, Type?> ResponseTypeCache = new(StringComparer.OrdinalIgnoreCase);
    private static int _cachedAssemblyCount;

    private readonly object _sync = new();
    private readonly List<CapturedGrpcCallRecord> _capturedCalls = [];
    private readonly string? _targetHostOrPrefix;
    private readonly bool _isUriPrefix;
    private long _totalInterceptedCalls;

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

    /// <summary>Gets the thread-safe total number of outbound gRPC calls intercepted by this handler instance.</summary>
    public long TotalInterceptedCalls => Volatile.Read(ref _totalInterceptedCalls);

    /// <summary>
    /// Returns captured outbound gRPC calls on this host-scoped handler recorded since <paramref name="interceptCountBefore"/>
    /// that belong to the active probe (excluding calls explicitly tagged with a different correlation ID or W3C trace ID
    /// from concurrent requests or background hosted services).
    /// </summary>
    public IReadOnlyList<CapturedGrpcCallRecord> GetCallsForProbe(
        long interceptCountBefore,
        string? probeCorrelationId = null,
        string? probeTraceId = null)
    {
        long countAfter = Volatile.Read(ref _totalInterceptedCalls);
        if (countAfter <= interceptCountBefore)
        {
            return [];
        }

        IReadOnlyList<CapturedGrpcCallRecord> snapshot = CapturedCalls;
        if (snapshot.Count == 0)
        {
            return [];
        }

        long rawDelta = countAfter - interceptCountBefore;
        int takeCount = (int)Math.Min(rawDelta, snapshot.Count);
        int startIndex = snapshot.Count - takeCount;

        string? expectedCorr = string.IsNullOrWhiteSpace(probeCorrelationId) ? null : probeCorrelationId.Trim();
        string? expectedTrace = string.IsNullOrWhiteSpace(probeTraceId) ? null : probeTraceId.Trim();

        List<CapturedGrpcCallRecord> matched = new(takeCount);
        for (int i = startIndex; i < snapshot.Count; i++)
        {
            CapturedGrpcCallRecord call = snapshot[i];
            if (!CallBelongsToProbe(call, expectedCorr, expectedTrace))
            {
                continue;
            }

            matched.Add(call);
        }

        return matched;
    }

    private static bool CallBelongsToProbe(
        CapturedGrpcCallRecord call,
        string? expectedCorrelationId,
        string? expectedTraceId)
    {
        // Aspect 1 strict positive attribution: a virtual gRPC hit belongs to a probe ONLY when
        // its correlation ID (header or originating probe async flow) matches expectedCorrelationId,
        // or (when no correlation ID was present) its W3C TraceId positively matches expectedTraceId.
        // An unattributed hit (e.g. background OwnHostPoller or ForeignHost) belongs to NO probe.
        if (expectedCorrelationId is null && expectedTraceId is null)
        {
            return true;
        }

        string? callCorr = !string.IsNullOrWhiteSpace(call.AttributedCorrelationId)
            ? call.AttributedCorrelationId.Trim()
            : (TryGetHeaderValue(call.Headers, "X-Correlation-Id")
                ?? TryGetHeaderValue(call.Headers, "X-Request-Id"));

        if (!string.IsNullOrWhiteSpace(callCorr))
        {
            return expectedCorrelationId is not null
                && string.Equals(callCorr, expectedCorrelationId, StringComparison.OrdinalIgnoreCase);
        }

        if (expectedTraceId is not null)
        {
            string? callTrace = !string.IsNullOrWhiteSpace(call.TraceId)
                ? call.TraceId.Trim()
                : ExtractTraceIdFromTraceparent(TryGetHeaderValue(call.Headers, "traceparent"));
            if (!string.IsNullOrWhiteSpace(callTrace))
            {
                return string.Equals(callTrace, expectedTraceId, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static string? TryGetHeaderValue(IReadOnlyDictionary<string, string> headers, string key)
    {
        return headers.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }

    private static string? ExtractTraceIdFromTraceparent(string? traceparent)
    {
        if (string.IsNullOrWhiteSpace(traceparent))
        {
            return null;
        }

        string[] parts = traceparent.Trim().Split('-');
        return parts.Length >= 2 && parts[1].Length == 32 ? parts[1] : null;
    }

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

    /// <summary>Alias for <see cref="CapturedCalls"/> exposing observed outbound gRPC requests for probe snapshotting.</summary>
    public IReadOnlyList<CapturedGrpcCallRecord> ObservedRequests => CapturedCalls;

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
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Matches(request))
        {
            return await BuildGrpcResponseAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (InnerHandler is not null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            RequestMessage = request,
            ReasonPhrase = "Unmatched virtual gRPC downstream request with no inner handler"
        };
    }

    internal HttpResponseMessage BuildGrpcResponse(HttpRequestMessage request)
    {
        byte[]? bodyBytes = TryCaptureRequestBodyBytesSync(request);
        return BuildGrpcResponseCore(request, bodyBytes);
    }

    internal async Task<HttpResponseMessage> BuildGrpcResponseAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        byte[]? bodyBytes = await TryCaptureRequestBodyBytesAsync(request, cancellationToken).ConfigureAwait(false);
        return BuildGrpcResponseCore(request, bodyBytes);
    }

    private HttpResponseMessage BuildGrpcResponseCore(HttpRequestMessage request, byte[]? requestBodyBytes)
    {
        CapturedGrpcCallRecord record = CaptureRecord(request, requestBodyBytes);
        lock (_sync)
        {
            _capturedCalls.Add(record);
        }

        Interlocked.Increment(ref _totalInterceptedCalls);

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
        byte[]? payload = customMessage ?? TrySynthesizeSchemaValidProtobufPayload(record);
        byte[] frame = payload is null ? EmptyGrpcProtobufFrame : WrapGrpcLengthPrefixedFrame(payload);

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

    /// <summary>
    /// Attempts pure-BCL reflection discovery and synthesis of a schema-valid Protobuf response message
    /// for <paramref name="record"/> so callers parsing GUIDs, dates, codes, or timestamps from virtualized
    /// gRPC replies do not crash with synthetic empty-string parsing failures.
    /// </summary>
    internal static byte[]? TrySynthesizeSchemaValidProtobufPayload(CapturedGrpcCallRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.GrpcPath))
        {
            return null;
        }

        try
        {
            Type? responseType = ResolveResponseMessageType(record.GrpcPath);
            if (responseType is null)
            {
                return null;
            }

            object? instance = Activator.CreateInstance(responseType);
            if (instance is null)
            {
                return null;
            }

            string? headerTenantCode = ExtractHeaderTenantCode(record.Headers);
            PopulateStubProtobufMessage(instance, headerTenantCode, depth: 0);
            return TrySerializeProtobufMessage(instance);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[VirtualGrpcDownstreamHandler] Falling back to empty protobuf frame for '{GrpcPath}': {Message}",
                record.GrpcPath,
                ex.Message);
            return null;
        }
    }

    private static Type? ResolveResponseMessageType(string grpcPath)
    {
        Assembly[] loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        int assemblyCount = loadedAssemblies.Length;
        if (Volatile.Read(ref _cachedAssemblyCount) != assemblyCount)
        {
            ResponseTypeCache.Clear();
            Volatile.Write(ref _cachedAssemblyCount, assemblyCount);
        }

        return ResponseTypeCache.GetOrAdd(grpcPath, path => FindResponseMessageTypeUncached(path, loadedAssemblies));
    }

    private static Type? FindResponseMessageTypeUncached(string grpcPath, Assembly[] loadedAssemblies)
    {
        string[] segments = grpcPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return null;
        }

        string serviceFullName = segments[^2].Trim();
        string methodName = segments[^1].Trim();
        if (string.IsNullOrWhiteSpace(serviceFullName) || string.IsNullOrWhiteSpace(methodName))
        {
            return null;
        }

        int lastDot = serviceFullName.LastIndexOf('.');
        string serviceShortName = lastDot >= 0 && lastDot + 1 < serviceFullName.Length
            ? serviceFullName[(lastDot + 1)..]
            : serviceFullName;
        string[] serviceTokens = serviceFullName
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Where(static tok => tok.Length > 1 && !tok.StartsWith('v'))
            .ToArray();

        List<Assembly> candidateAssemblies = [];
        foreach (Assembly asm in loadedAssemblies)
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            string? asmName = asm.GetName().Name;
            if (string.IsNullOrWhiteSpace(asmName) || IsExcludedSystemAssembly(asmName))
            {
                continue;
            }

            candidateAssemblies.Add(asm);
        }

        // Pass 1: Exact Grpc.Core.Method<TRequest, TResponse> (or Method`2) static descriptor field lookup
        foreach (Assembly asm in candidateAssemblies)
        {
            foreach (Type type in GetLoadableTypes(asm))
            {
                if (type.IsGenericTypeDefinition)
                {
                    continue;
                }

                FieldInfo[] staticFields;
                try
                {
                    staticFields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[VirtualGrpcDownstreamHandler] Skipped inspecting static fields on '{Type}': {Message}",
                        type.FullName,
                        ex.Message);
                    continue;
                }

                foreach (FieldInfo field in staticFields)
                {
                    Type fieldType = field.FieldType;
                    if (!fieldType.IsGenericType
                        || fieldType.GetGenericArguments().Length != 2
                        || !string.Equals(fieldType.Name, "Method`2", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        object? methodDescriptor = field.GetValue(null);
                        if (methodDescriptor is null)
                        {
                            continue;
                        }

                        string? descriptorService = fieldType.GetProperty("ServiceName", BindingFlags.Public | BindingFlags.Instance)
                            ?.GetValue(methodDescriptor) as string;
                        string? descriptorMethod = fieldType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)
                            ?.GetValue(methodDescriptor) as string;

                        if (string.Equals(descriptorService, serviceFullName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(descriptorMethod, methodName, StringComparison.OrdinalIgnoreCase))
                        {
                            Type responseCandidate = fieldType.GetGenericArguments()[1];
                            if (IsProtobufMessageType(responseCandidate))
                            {
                                return responseCandidate;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[VirtualGrpcDownstreamHandler] Could not inspect gRPC method field '{Type}.{Field}': {Message}",
                            type.FullName,
                            field.Name,
                            ex.Message);
                    }
                }
            }
        }

        // Pass 2: Generated client/service class method return type (*Client / *Base / exact service short name)
        foreach (Assembly asm in candidateAssemblies)
        {
            foreach (Type type in GetLoadableTypes(asm))
            {
                if (type.IsGenericTypeDefinition)
                {
                    continue;
                }

                string typeName = type.Name;
                bool nameMatchesService = string.Equals(typeName, serviceShortName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(typeName, $"{serviceShortName}Client", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(typeName, $"{serviceShortName}Base", StringComparison.OrdinalIgnoreCase);
                if (!nameMatchesService)
                {
                    continue;
                }

                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[VirtualGrpcDownstreamHandler] Skipped inspecting methods on '{Type}': {Message}",
                        type.FullName,
                        ex.Message);
                    continue;
                }

                foreach (MethodInfo method in methods)
                {
                    if (!string.Equals(method.Name, methodName, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(method.Name, $"{methodName}Async", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Type? candidate = UnwrapAsyncReturnType(method.ReturnType);
                    if (candidate is not null && IsProtobufMessageType(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        // Pass 3: Name-based Protobuf message match (*Reply / *Response / *Snapshot)
        string strippedMethod = StripMethodPrefix(methodName);
        HashSet<string> candidateTypeNames = new(StringComparer.OrdinalIgnoreCase)
        {
            $"{methodName}Reply",
            $"{methodName}Response",
            $"{methodName}Snapshot",
            $"{strippedMethod}Reply",
            $"{strippedMethod}Response",
            $"{strippedMethod}Snapshot"
        };

        Type? bestMatch = null;
        int bestScore = -1;
        foreach (Assembly asm in candidateAssemblies)
        {
            foreach (Type type in GetLoadableTypes(asm))
            {
                if (!candidateTypeNames.Contains(type.Name) || !IsProtobufMessageType(type))
                {
                    continue;
                }

                int score = 0;
                string ns = type.Namespace ?? string.Empty;
                foreach (string token in serviceTokens)
                {
                    if (ns.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 2;
                    }
                }

                if (type.Name.StartsWith(methodName, StringComparison.OrdinalIgnoreCase))
                {
                    score += 1;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMatch = type;
                }
            }
        }

        return bestMatch;
    }

    private static Type? UnwrapAsyncReturnType(Type returnType)
    {
        if (!returnType.IsGenericType)
        {
            return returnType;
        }

        string genericName = returnType.GetGenericTypeDefinition().Name;
        if (string.Equals(genericName, "Task`1", StringComparison.Ordinal)
            || string.Equals(genericName, "ValueTask`1", StringComparison.Ordinal)
            || string.Equals(genericName, "AsyncUnaryCall`1", StringComparison.Ordinal))
        {
            return returnType.GetGenericArguments()[0];
        }

        return returnType;
    }

    private static string StripMethodPrefix(string methodName)
    {
        string[] prefixes = ["Get", "List", "Find", "Fetch", "Query", "Load"];
        foreach (string prefix in prefixes)
        {
            if (methodName.Length > prefix.Length
                && methodName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return methodName[prefix.Length..];
            }
        }

        return methodName;
    }

    private static bool IsProtobufMessageType(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition || type.IsPrimitive || type == typeof(string))
        {
            return false;
        }

        if (type.GetConstructor(Type.EmptyTypes) is null)
        {
            return false;
        }

        if (type.GetInterface("Google.Protobuf.IMessage") is not null)
        {
            return true;
        }

        MethodInfo? toByteArray = type.GetMethod("ToByteArray", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        return toByteArray is not null && toByteArray.ReturnType == typeof(byte[]);
    }

    private static void PopulateStubProtobufMessage(object instance, string? headerTenantCode, int depth)
    {
        if (depth > 2)
        {
            return;
        }

        Type messageType = instance.GetType();
        foreach (PropertyInfo prop in messageType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (string.Equals(prop.Name, "Descriptor", StringComparison.Ordinal)
                || string.Equals(prop.Name, "Parser", StringComparison.Ordinal))
            {
                continue;
            }

            Type propType = prop.PropertyType;
            try
            {
                if (propType == typeof(string))
                {
                    prop.SetValue(instance, SynthesizeStubString(prop.Name, headerTenantCode));
                }
                else if (string.Equals(propType.FullName, "Google.Protobuf.WellKnownTypes.Timestamp", StringComparison.Ordinal))
                {
                    MethodInfo? fromDateTime = propType.GetMethod(
                        "FromDateTime",
                        BindingFlags.Public | BindingFlags.Static,
                        [typeof(DateTime)]);
                    if (fromDateTime is not null)
                    {
                        object? ts = fromDateTime.Invoke(null, [DateTime.UtcNow]);
                        if (ts is not null)
                        {
                            prop.SetValue(instance, ts);
                        }
                    }
                }
                else if (propType == typeof(int))
                {
                    prop.SetValue(instance, 1);
                }
                else if (propType == typeof(long))
                {
                    prop.SetValue(instance, 1L);
                }
                else if (propType == typeof(uint))
                {
                    prop.SetValue(instance, 1U);
                }
                else if (propType == typeof(ulong))
                {
                    prop.SetValue(instance, 1UL);
                }
                else if (propType == typeof(double))
                {
                    prop.SetValue(instance, 1.0);
                }
                else if (propType == typeof(float))
                {
                    prop.SetValue(instance, 1.0f);
                }
                else if (propType == typeof(bool))
                {
                    prop.SetValue(instance, true);
                }
                else if (propType.IsEnum)
                {
                    Array values = Enum.GetValues(propType);
                    if (values.Length > 0)
                    {
                        prop.SetValue(instance, values.GetValue(values.Length > 1 ? 1 : 0));
                    }
                }
                else if (depth < 2 && IsProtobufMessageType(propType))
                {
                    object? nested = Activator.CreateInstance(propType);
                    if (nested is not null)
                    {
                        PopulateStubProtobufMessage(nested, headerTenantCode, depth + 1);
                        prop.SetValue(instance, nested);
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[VirtualGrpcDownstreamHandler] Skipped stub property '{Prop}' on '{Type}': {Message}",
                    prop.Name,
                    messageType.Name,
                    ex.Message);
            }
        }
    }

    private static string SynthesizeStubString(string propertyName, string? headerTenantCode)
    {
        if (propertyName.Contains("Id", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Guid", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Uuid", StringComparison.OrdinalIgnoreCase))
        {
            return DeterministicStubGuid;
        }

        if (propertyName.Contains("Month", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("Date", StringComparison.OrdinalIgnoreCase))
        {
            return "2026-12-01";
        }

        if (propertyName.Contains("Code", StringComparison.OrdinalIgnoreCase))
        {
            // Keep synthetic stub codes deterministic and tenant-neutral so security oracles never mistake
            // echoed request headers on a virtualized downstream for real cross-tenant data leakage.
            _ = headerTenantCode;
            return "STUB";
        }

        if (propertyName.Contains("Status", StringComparison.OrdinalIgnoreCase))
        {
            return "Pending";
        }

        return "virtual-stub";
    }

    private static string? ExtractHeaderTenantCode(IReadOnlyDictionary<string, string> headers)
    {
        foreach (string key in new[] { "x-site-code", "x-tenant-id", "tenant-id", "site-code" })
        {
            if (headers.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
        }

        return null;
    }

    private static byte[]? TrySerializeProtobufMessage(object message)
    {
        Type messageType = message.GetType();
        Type? iMessageInterface = messageType.GetInterface("Google.Protobuf.IMessage");
        if (iMessageInterface is not null)
        {
            Type? extensionsType = iMessageInterface.Assembly.GetType("Google.Protobuf.MessageExtensions");
            MethodInfo? toByteArray = extensionsType?.GetMethod(
                "ToByteArray",
                BindingFlags.Public | BindingFlags.Static,
                [iMessageInterface]);

            if (toByteArray is not null)
            {
                return toByteArray.Invoke(null, [message]) as byte[];
            }

            Type? codedOutputType = iMessageInterface.Assembly.GetType("Google.Protobuf.CodedOutputStream");
            MethodInfo? writeTo = messageType.GetMethod(
                "WriteTo",
                BindingFlags.Public | BindingFlags.Instance,
                codedOutputType is null ? Type.EmptyTypes : [codedOutputType]);
            if (codedOutputType is not null && writeTo is not null)
            {
                ConstructorInfo? streamCtor = codedOutputType.GetConstructor([typeof(Stream)]);
                if (streamCtor is not null)
                {
                    using MemoryStream ms = new();
                    object codedOut = streamCtor.Invoke([ms]);
                    writeTo.Invoke(message, [codedOut]);
                    codedOutputType.GetMethod("Flush", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                        ?.Invoke(codedOut, null);
                    return ms.ToArray();
                }
            }
        }

        MethodInfo? instanceToByteArray = messageType.GetMethod(
            "ToByteArray",
            BindingFlags.Public | BindingFlags.Instance,
            Type.EmptyTypes);
        if (instanceToByteArray is not null && instanceToByteArray.ReturnType == typeof(byte[]))
        {
            return instanceToByteArray.Invoke(message, null) as byte[];
        }

        return null;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            return rtle.Types.OfType<Type>();
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[VirtualGrpcDownstreamHandler] Could not enumerate types in assembly '{Assembly}': {Message}",
                assembly.GetName().Name,
                ex.Message);
            return [];
        }
    }

    private static bool IsExcludedSystemAssembly(string assemblyName)
    {
        return assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "System", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "mscorlib", StringComparison.OrdinalIgnoreCase)
            || string.Equals(assemblyName, "netstandard", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Newtonsoft.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Google.Protobuf", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Grpc.", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// Inspects captured gRPC request frame bytes (stripping the 5-byte gRPC uncompressed frame header when present)
    /// and checks whether <paramref name="expectedValue"/> appears in either length-delimited Protobuf fields
    /// (including nested submessages) or UTF-8 payload text (case-insensitive).
    /// </summary>
    /// <param name="grpcFrameBytes">Captured raw or gRPC-framed Protobuf bytes.</param>
    /// <param name="expectedValue">Expected context or tenant value to search for.</param>
    /// <returns><see langword="true"/> when <paramref name="expectedValue"/> is present in the Protobuf payload; otherwise <see langword="false"/>.</returns>
    public static bool ContainsValueInProtobufPayload(byte[]? grpcFrameBytes, string expectedValue)
    {
        if (grpcFrameBytes is null || grpcFrameBytes.Length == 0 || string.IsNullOrWhiteSpace(expectedValue))
        {
            return false;
        }

        string needle = expectedValue.Trim();
        ReadOnlySpan<byte> span = grpcFrameBytes.AsSpan();

        // Strip standard 5-byte uncompressed gRPC frame header (1-byte compressed flag + 4-byte big-endian length) when present.
        if (span.Length >= 5 && span[0] == 0x00)
        {
            int frameLen = (span[1] << 24) | (span[2] << 16) | (span[3] << 8) | span[4];
            if (frameLen > 0)
            {
                int available = Math.Min(frameLen, span.Length - 5);
                ReadOnlySpan<byte> unframed = span.Slice(5, available);
                if (ScanProtobufPayloadForValue(unframed, needle))
                {
                    return true;
                }
            }
            else if (frameLen == 0 && span.Length == 5)
            {
                return false;
            }
        }

        return ScanProtobufPayloadForValue(span, needle);
    }

    private static bool ScanProtobufPayloadForValue(ReadOnlySpan<byte> payload, string needle)
    {
        if (payload.Length == 0)
        {
            return false;
        }

        if (ScanProtobufLengthDelimitedFields(payload, needle, depth: 0))
        {
            return true;
        }

        string utf8Text = Encoding.UTF8.GetString(payload);
        return utf8Text.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ScanProtobufLengthDelimitedFields(ReadOnlySpan<byte> span, string needle, int depth)
    {
        if (depth > 4 || span.Length == 0)
        {
            return false;
        }

        int offset = 0;
        while (offset < span.Length)
        {
            if (!TryReadProtobufVarint(span, ref offset, out ulong tag))
            {
                break;
            }

            ulong fieldNumber = tag >> 3;
            int wireType = (int)(tag & 0x07);
            if (fieldNumber == 0)
            {
                break;
            }

            switch (wireType)
            {
                case 0: // Varint
                    if (!TryReadProtobufVarint(span, ref offset, out _))
                    {
                        return false;
                    }
                    break;
                case 1: // 64-bit fixed
                    if (offset + 8 > span.Length)
                    {
                        return false;
                    }
                    offset += 8;
                    break;
                case 2: // Length-delimited (string, bytes, embedded message)
                    if (!TryReadProtobufVarint(span, ref offset, out ulong rawLen)
                        || rawLen > (ulong)(span.Length - offset))
                    {
                        return false;
                    }

                    int fieldLen = (int)rawLen;
                    ReadOnlySpan<byte> fieldSlice = span.Slice(offset, fieldLen);
                    offset += fieldLen;

                    if (fieldLen > 0)
                    {
                        string fieldText = Encoding.UTF8.GetString(fieldSlice);
                        if (fieldText.Contains(needle, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        if (depth < 4 && ScanProtobufLengthDelimitedFields(fieldSlice, needle, depth + 1))
                        {
                            return true;
                        }
                    }
                    break;
                case 5: // 32-bit fixed
                    if (offset + 4 > span.Length)
                    {
                        return false;
                    }
                    offset += 4;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool TryReadProtobufVarint(ReadOnlySpan<byte> span, ref int offset, out ulong value)
    {
        value = 0;
        int shift = 0;

        while (offset < span.Length && shift < 64)
        {
            byte b = span[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }

    private static async Task<byte[]?> TryCaptureRequestBodyBytesAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            return null;
        }

        try
        {
            using CappedCaptureStream captureStream = new(MaxCapturedRequestBodyBytes);
            await request.Content.CopyToAsync(captureStream, cancellationToken).ConfigureAwait(false);
            return captureStream.ToCapturedArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[VirtualGrpcDownstreamHandler] Could not capture outbound gRPC request body bytes for '{GrpcPath}': {Message}",
                request.RequestUri?.AbsolutePath ?? "<unknown>",
                ex.Message);
            return null;
        }
    }

    private static byte[]? TryCaptureRequestBodyBytesSync(HttpRequestMessage request)
    {
        if (request.Content is null)
        {
            return null;
        }

        try
        {
            using CappedCaptureStream captureStream = new(MaxCapturedRequestBodyBytes);
            request.Content.CopyTo(captureStream, context: null, CancellationToken.None);
            return captureStream.ToCapturedArray();
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[VirtualGrpcDownstreamHandler] Could not synchronously capture outbound gRPC request body bytes for '{GrpcPath}': {Message}",
                request.RequestUri?.AbsolutePath ?? "<unknown>",
                ex.Message);
            return null;
        }
    }

    private static CapturedGrpcCallRecord CaptureRecord(HttpRequestMessage request, byte[]? requestBodyBytes)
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
        string? headerCorr = TryGetHeaderValue(headers, "X-Correlation-Id")
            ?? TryGetHeaderValue(headers, "X-Request-Id");
        string? attributedCorr = !string.IsNullOrWhiteSpace(headerCorr)
            ? headerCorr
            : (!string.IsNullOrWhiteSpace(SecurityProbeCorrelationContext.CurrentProbeCorrelationId)
                ? SecurityProbeCorrelationContext.CurrentProbeCorrelationId
                : null);
        string? traceId = Activity.Current is { TraceId: var tid } && tid != default
            ? tid.ToString()
            : (ExtractTraceIdFromTraceparent(TryGetHeaderValue(headers, "traceparent"))
                ?? SecurityProbeCorrelationContext.CurrentProbeTraceId);
        return new CapturedGrpcCallRecord(
            uri,
            uri.AbsolutePath,
            request.Content?.Headers.ContentType?.MediaType,
            headers,
            DateTimeOffset.UtcNow,
            requestBodyBytes,
            TraceId: traceId,
            SequenceNumber: SqlStatementSqlParser.NextSequenceNumber(),
            AttributedCorrelationId: attributedCorr);
    }

    private sealed class CappedCaptureStream(int maxBytes) : Stream
    {
        private readonly MemoryStream _buffer = new(Math.Min(maxBytes, 4096));
        private int _captured;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _captured;
        public override long Position
        {
            get => _captured;
            set => throw new NotSupportedException();
        }

        public byte[]? ToCapturedArray() => _captured > 0 ? _buffer.ToArray() : null;

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            int remaining = maxBytes - _captured;
            if (remaining <= 0 || count <= 0)
            {
                return;
            }

            int toCopy = Math.Min(count, remaining);
            _buffer.Write(buffer, offset, toCopy);
            _captured += toCopy;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int remaining = maxBytes - _captured;
            if (remaining <= 0 || buffer.Length == 0)
            {
                return;
            }

            int toCopy = Math.Min(buffer.Length, remaining);
            _buffer.Write(buffer[..toCopy]);
            _captured += toCopy;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class PipelineAdapter(VirtualGrpcDownstreamHandler owner) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (owner.Matches(request))
            {
                return await owner.BuildGrpcResponseAsync(request, cancellationToken).ConfigureAwait(false);
            }

            if (InnerHandler is not null)
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                RequestMessage = request,
                ReasonPhrase = "Unmatched virtual gRPC downstream request with no inner handler"
            };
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
    /// or <c>X-Tenant-Id</c>) identically to its downstream gRPC call (either via gRPC metadata headers or inside
    /// the serialized Protobuf request payload). Emits <c>MSEC305</c> (<c>CWE-441</c>) when the BFF drops or mutates
    /// the tenant/context value across the HTTP-to-gRPC boundary.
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
    public Task<IReadOnlyList<MSecurityFinding>> VerifyConfusedDeputyMetadataAsync(
        HttpClient client,
        VirtualGrpcDownstreamHandler handler,
        HttpMethod method,
        string relativeUri,
        string expectedMetadataHeader,
        string expectedMetadataValue,
        Action<HttpRequestMessage>? configureRequest = null,
        CancellationToken cancellationToken = default)
        => VerifyConfusedDeputyMetadataAsync(
            client,
            handler,
            method,
            relativeUri,
            expectedMetadataHeader,
            expectedMetadataValue,
            configureRequest,
            endpointAllowsAnonymous: false,
            cancellationToken);

    /// <summary>
    /// Verifies that an HTTP BFF endpoint propagates the required security metadata header (such as <c>TenantId</c>
    /// or <c>X-Tenant-Id</c>) identically to its downstream gRPC call (either via gRPC metadata headers or inside
    /// the serialized Protobuf request payload), honoring endpoint <see cref="MEndpointAuthMetadata.HasAllowAnonymous"/>.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the BFF service under test.</param>
    /// <param name="handler">Active <see cref="VirtualGrpcDownstreamHandler"/> attached to the BFF host.</param>
    /// <param name="method">HTTP method to send to the BFF.</param>
    /// <param name="relativeUri">Relative BFF endpoint URI.</param>
    /// <param name="expectedMetadataHeader">Metadata header name expected on outbound gRPC calls.</param>
    /// <param name="expectedMetadataValue">Expected header or Protobuf field value.</param>
    /// <param name="configureRequest">Optional callback to attach auth tokens, headers, or JSON content to the BFF HTTP request.</param>
    /// <param name="endpoint">Optional discovered endpoint metadata node used to inspect <c>[AllowAnonymous]</c> posture.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC305</c> findings (empty when context propagation is intact or not applicable).</returns>
    public Task<IReadOnlyList<MSecurityFinding>> VerifyConfusedDeputyMetadataAsync(
        HttpClient client,
        VirtualGrpcDownstreamHandler handler,
        HttpMethod method,
        string relativeUri,
        string expectedMetadataHeader,
        string expectedMetadataValue,
        Action<HttpRequestMessage>? configureRequest,
        MApiSecurityEndpointNode? endpoint,
        CancellationToken cancellationToken = default)
        => VerifyConfusedDeputyMetadataAsync(
            client,
            handler,
            method,
            relativeUri,
            expectedMetadataHeader,
            expectedMetadataValue,
            configureRequest,
            endpointAllowsAnonymous: endpoint?.EndpointAuth.HasAllowAnonymous == true
                || endpoint?.EndpointAuth.HasPublicEndpointAttribute == true,
            cancellationToken);

    /// <summary>
    /// Verifies that an HTTP BFF endpoint propagates the required security metadata header (such as <c>TenantId</c>
    /// or <c>X-Tenant-Id</c>) identically to its downstream gRPC call (either via gRPC metadata headers or inside
    /// the serialized Protobuf request payload). Suppresses false-positive <c>MSEC305</c> findings when the value
    /// is carried in the Protobuf body or when an explicitly <c>[AllowAnonymous]</c> endpoint / tenant lookup RPC
    /// executes without an authenticated user principal.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the BFF service under test.</param>
    /// <param name="handler">Active <see cref="VirtualGrpcDownstreamHandler"/> attached to the BFF host.</param>
    /// <param name="method">HTTP method to send to the BFF.</param>
    /// <param name="relativeUri">Relative BFF endpoint URI.</param>
    /// <param name="expectedMetadataHeader">Metadata header name expected on outbound gRPC calls.</param>
    /// <param name="expectedMetadataValue">Expected header or Protobuf field value.</param>
    /// <param name="configureRequest">Optional callback to attach auth tokens, headers, or JSON content to the BFF HTTP request.</param>
    /// <param name="endpointAllowsAnonymous">Whether the audited HTTP endpoint is explicitly decorated with <c>[AllowAnonymous]</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC305</c> findings (empty when context propagation is intact or not applicable).</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyConfusedDeputyMetadataAsync(
        HttpClient client,
        VirtualGrpcDownstreamHandler handler,
        HttpMethod method,
        string relativeUri,
        string expectedMetadataHeader,
        string expectedMetadataValue,
        Action<HttpRequestMessage>? configureRequest,
        bool endpointAllowsAnonymous,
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

            bool hasAuthenticatedPrincipal = HasAuthenticatedPrincipal(request, client);

            using HttpResponseMessage response = await client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<CapturedGrpcCallRecord> calls = handler.CapturedCalls;
            foreach (CapturedGrpcCallRecord call in calls)
            {
                bool hasHeader = call.Headers.TryGetValue(expectedMetadataHeader, out string? actualValue)
                    && !string.IsNullOrWhiteSpace(actualValue);
                bool headerMatches = hasHeader
                    && string.Equals(actualValue?.Trim(), expectedMetadataValue.Trim(), StringComparison.OrdinalIgnoreCase);

                if (headerMatches)
                {
                    continue;
                }

                bool headerMutated = hasHeader && !headerMatches;
                bool propagatedInProtobufBody = VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload(
                    call.RequestBodyBytes,
                    expectedMetadataValue);

                if (!headerMutated && propagatedInProtobufBody)
                {
                    continue;
                }

                // Do not emit false-positive MSEC305 Critical on pre-auth tenant-verification/lookup RPCs
                // called without an authenticated user principal (for example anonymous middleware calling
                // VerifyTenantInfo before establishing WorkContext). Anonymous endpoints invoking business
                // RPCs that drop tenant identity from both metadata headers and Protobuf body still trigger MSEC305.
                if (!headerMutated
                    && !hasAuthenticatedPrincipal
                    && IsTenantVerificationOrLookupRpc(call.GrpcPath))
                {
                    continue;
                }

                string propagationChannel = headerMutated
                    ? "Mutated(MetadataHeader)"
                    : "Missing(MetadataAndProtobufBody)";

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
                        (headerMutated
                            ? $"mutated '{expectedMetadataHeader}' from '{expectedMetadataValue}' to '{actualValue}'."
                            : $"dropped required security metadata header '{expectedMetadataHeader}' (absent from both gRPC metadata headers and Protobuf request payload)."),
                    Evidence =
                        $"BffStatus=HTTP {(int)response.StatusCode}; GrpcPath={call.GrpcPath}; ExpectedHeader={expectedMetadataHeader}={expectedMetadataValue}; ObservedValue={actualValue ?? "<missing>"}; DownstreamTargetKind=VirtualizedStub; TenantPropagationChannel={propagationChannel}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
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
    /// <c>INTERNAL</c>, and <c>CorruptedFrame</c>) and emits a single consolidated <c>MSEC306</c> finding per endpoint
    /// when the BFF returns an unhandled HTTP <c>500</c>, throws an unhandled exception, or leaks raw
    /// <c>RpcException</c>/Protobuf stack traces.
    /// </summary>
    /// <param name="client"><see cref="HttpClient"/> connected to the BFF service under test.</param>
    /// <param name="handler">Active <see cref="VirtualGrpcDownstreamHandler"/> attached to the BFF host.</param>
    /// <param name="method">HTTP method to send to the BFF.</param>
    /// <param name="relativeUri">Relative BFF endpoint URI.</param>
    /// <param name="configureRequest">Optional callback to attach auth headers or request body.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List containing at most one consolidated <c>MSEC306</c> resilience finding for the endpoint.</returns>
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
        List<ChaosFailureDetail> failures = [];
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
                        failures.Add(new ChaosFailureDetail(
                            faultMode,
                            ObservedStatus: statusCode,
                            LeakedStackTrace: leaksTrace,
                            UnhandledException: null));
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

                    failures.Add(new ChaosFailureDetail(
                        faultMode,
                        ObservedStatus: null,
                        LeakedStackTrace: false,
                        UnhandledException: $"{ex.GetType().FullName}: {ex.Message}"));
                }
            }
        }
        finally
        {
            handler.Mode = originalMode;
        }

        if (failures.Count == 0)
        {
            return [];
        }

        string failedModesCsv = string.Join(", ", failures.Select(static f => f.Mode.ToString()));
        bool anyLeakedTrace = failures.Any(static f => f.LeakedStackTrace);
        bool anyUnhandledException = failures.Any(static f => !string.IsNullOrWhiteSpace(f.UnhandledException));

        List<int> distinctStatuses = failures
            .Where(static f => f.ObservedStatus.HasValue)
            .Select(static f => f.ObservedStatus.GetValueOrDefault())
            .Distinct()
            .ToList();
        string observedStatusSummary = distinctStatuses.Count > 0
            ? string.Join(",", distinctStatuses.Select(static s => s.ToString(CultureInfo.InvariantCulture)))
            : "Exception";

        MSecuritySeverity severity = anyLeakedTrace || anyUnhandledException
            ? MSecuritySeverity.High
            : MSecuritySeverity.Medium;

        string message;
        if (anyUnhandledException)
        {
            message =
                $"{endpointId}: Downstream gRPC chaos faults [{failedModesCsv}] ({failures.Count}/{ChaosModes.Length}) caused unhandled exception / HTTP {observedStatusSummary} instead of graceful degradation.";
        }
        else if (anyLeakedTrace)
        {
            message =
                $"{endpointId}: Downstream gRPC chaos faults [{failedModesCsv}] ({failures.Count}/{ChaosModes.Length}) caused unhandled HTTP {observedStatusSummary} with raw RpcException/Protobuf trace leak instead of graceful degradation.";
        }
        else
        {
            message =
                $"{endpointId}: Downstream gRPC chaos faults [{failedModesCsv}] ({failures.Count}/{ChaosModes.Length}) caused unhandled HTTP {observedStatusSummary} instead of graceful degradation.";
        }

        StringBuilder evidence = new();
        evidence.Append("FailedModes=[").Append(failedModesCsv).Append("] (")
            .Append(failures.Count).Append('/').Append(ChaosModes.Length).Append("); ")
            .Append("ObservedStatus=").Append(observedStatusSummary).Append("; ")
            .Append("LeakedStackTrace=").Append(anyLeakedTrace);

        if (anyUnhandledException)
        {
            string exceptionsSummary = string.Join(
                " | ",
                failures
                    .Where(static f => !string.IsNullOrWhiteSpace(f.UnhandledException))
                    .Select(static f => $"{f.Mode}:{f.UnhandledException}"));
            evidence.Append("; UnhandledExceptions=[").Append(exceptionsSummary).Append(']');
        }

        evidence.Append("; DownstreamTargetKind=VirtualizedStub");

        return
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC306,
                Severity = severity,
                OwaspApiCategory = "API10:2023",
                OwaspTop10Category = "A10:2025",
                CweId = "CWE-755",
                EndpointId = endpointId,
                LocationType = nameof(VirtualGrpcDownstreamVerifier),
                LocationMember = string.Join(",", failures.Select(static f => f.Mode.ToString())),
                Message = message,
                Evidence = evidence.ToString(),
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            }
        ];
    }

    private static bool HasAuthenticatedPrincipal(HttpRequestMessage request, HttpClient client)
    {
        if (request.Headers.Authorization is not null || client.DefaultRequestHeaders.Authorization is not null)
        {
            return true;
        }

        return ContainsAuthHeader(request.Headers) || ContainsAuthHeader(client.DefaultRequestHeaders);
    }

    private static bool ContainsAuthHeader(HttpHeaders headers)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            string name = header.Key;
            bool hasNonEmptyValue = header.Value.Any(static v => !string.IsNullOrWhiteSpace(v));
            if (!hasNonEmptyValue)
            {
                continue;
            }

            if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "X-Api-Key", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Api-Key", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "UserIdentifier", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "X-User-Id", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "X-Dev-User-Id", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsTenantVerificationOrLookupRpc(string? grpcPath)
    {
        if (string.IsNullOrWhiteSpace(grpcPath))
        {
            return false;
        }

        string normalized = grpcPath.Trim();
        bool mentionsTenantScope =
            normalized.Contains("tenant", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("site", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("organization", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("org", StringComparison.OrdinalIgnoreCase);

        bool mentionsLookupOrVerify =
            normalized.Contains("verify", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("validate", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("check", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("exists", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("lookup", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("resolve", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("find", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("get", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("info", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("status", StringComparison.OrdinalIgnoreCase);

        return mentionsTenantScope && mentionsLookupOrVerify;
    }

    private sealed record ChaosFailureDetail(
        VirtualGrpcFaultMode Mode,
        int? ObservedStatus,
        bool LeakedStackTrace,
        string? UnhandledException);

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
