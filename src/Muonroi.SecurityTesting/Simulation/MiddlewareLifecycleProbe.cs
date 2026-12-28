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
/// <param name="ResponseBodySnippet">Optional truncated HTTP response body snippet captured when a downstream exception was converted to HTTP <c>200 OK</c> or when the final HTTP status code is <c>5xx</c>.</param>
/// <param name="TopAppFrame">Optional first non-framework stack frame extracted from the caught downstream exception.</param>
/// <param name="RequestBodySnippet">Optional bounded UTF-8 request body snippet captured when the request stream is seekable and the final HTTP status code is <c>5xx</c>.</param>
/// <param name="IsIntentionalFaultInjectionWindow">Whether this request executed inside an intentional chaos fault-injection scope (such as <c>MSEC306</c> downstream resilience probes).</param>
/// <param name="TopThrowingFrame">Optional innermost normalized stack frame (including framework/middleware frames) where the caught downstream exception was thrown, used for root-cause deduplication when <paramref name="TopAppFrame"/> is absent.</param>
/// <param name="SwallowSite">Optional middleware pipeline component identifier where the downstream exception stopped propagating (caught and swallowed without rethrowing), used as the primary grouping key for <c>MSEC302</c>.</param>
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
    string? TraceId = null,
    string? ResponseBodySnippet = null,
    string? TopAppFrame = null,
    string? RequestBodySnippet = null,
    bool IsIntentionalFaultInjectionWindow = false,
    string? TopThrowingFrame = null,
    string? SwallowSite = null);

/// <summary>
/// <see cref="IStartupFilter"/> registered when <c>MuonroiSecurityTestOptions.EnableDeepRuntimeSimulation</c> is enabled.
/// Wraps every middleware component in the application pipeline to capture downstream exceptions, final status codes,
/// and response headers into <see cref="ISecurityTestHostContext.Properties"/> under
/// <see cref="MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class MiddlewareLifecycleStartupFilter : IStartupFilter
{
    private const int MaxResponseBodyCaptureBytes = 4096;
    private const int MaxResponseBodySnippetLength = 512;
    private const int MaxRequestBodyCaptureBytes = 4096;
    private const int MaxRequestBodySnippetLength = 512;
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
                bool isIntentionalFaultInjection = MiddlewareLifecycleProbe.IsInChaosFaultInjectionScope;
                string? probeId = httpContext.Request.Headers.TryGetValue(MiddlewareLifecycleProbe.ProbeIdHeaderName, out Microsoft.Extensions.Primitives.StringValues rawProbeId)
                    && !string.IsNullOrWhiteSpace(rawProbeId.ToString())
                        ? rawProbeId.ToString().Trim()
                        : httpContext.TraceIdentifier;
                if (!string.IsNullOrWhiteSpace(probeId))
                {
                    httpContext.TraceIdentifier = probeId;
                }

                string? traceId = Activity.Current?.TraceId.ToString();

                bool shouldSniffBody = !httpContext.WebSockets.IsWebSocketRequest
                    && !(httpContext.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) ?? false);

                if (shouldSniffBody
                    && !httpContext.Request.Body.CanSeek
                    && IsBodyBearingMethod(httpContext.Request.Method)
                    && httpContext.Request.ContentLength is > 0 and <= MaxRequestBodyCaptureBytes
                    && IsTextualRequestContentType(httpContext.Request.ContentType))
                {
                    try
                    {
                        httpContext.Request.EnableBuffering();
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[MiddlewareLifecycleStartupFilter] Failed to enable request buffering for {Method} {Path}: {Message}",
                            httpContext.Request.Method,
                            httpContext.Request.Path.Value ?? "/",
                            ex.Message);
                    }
                }

                Stream originalResponseBody = httpContext.Response.Body;
                ResponseBodySnippetTeeStream? bodyTee = null;

                if (shouldSniffBody)
                {
                    bodyTee = new ResponseBodySnippetTeeStream(originalResponseBody, MaxResponseBodyCaptureBytes);
                    httpContext.Response.Body = bodyTee;
                }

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
                    if (bodyTee is not null)
                    {
                        httpContext.Response.Body = originalResponseBody;
                    }

                    if (string.IsNullOrEmpty(tracker.DownstreamExceptionType))
                    {
                        Exception? handledError = httpContext.Features.Get<IExceptionHandlerFeature>()?.Error
                            ?? httpContext.Features.Get<IExceptionHandlerPathFeature>()?.Error;
                        if (handledError is not null)
                        {
                            tracker.RecordException(handledError);
                            tracker.TryRecordSwallowSite("ExceptionHandlerFeature");
                        }
                    }

                    isIntentionalFaultInjection |= MiddlewareLifecycleProbe.IsInChaosFaultInjectionScope;
                    traceId ??= Activity.Current?.TraceId.ToString();
                    int finalStatusCode = httpContext.Response.StatusCode;
                    bool swallowedToOk = !string.IsNullOrEmpty(tracker.DownstreamExceptionType)
                        && !tracker.ExceptionEscaped
                        && finalStatusCode == StatusCodes.Status200OK;

                    string? responseBodySnippet = null;
                    if ((swallowedToOk || finalStatusCode >= StatusCodes.Status500InternalServerError) && bodyTee is not null)
                    {
                        string? captured = bodyTee.TryDecodeCapturedUtf8();
                        if (!string.IsNullOrWhiteSpace(captured))
                        {
                            responseBodySnippet = captured.Length <= MaxResponseBodySnippetLength
                                ? captured
                                : captured[..MaxResponseBodySnippetLength];
                        }
                    }

                    bodyTee?.Dispose();

                    string? requestBodySnippet = null;
                    if (finalStatusCode >= StatusCodes.Status500InternalServerError)
                    {
                        requestBodySnippet = await TryReadSeekableRequestBodySnippetAsync(httpContext.Request)
                            .ConfigureAwait(false);
                    }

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
                        traceId,
                        responseBodySnippet,
                        tracker.TopAppFrame,
                        requestBodySnippet,
                        isIntentionalFaultInjection,
                        tracker.TopThrowingFrame,
                        tracker.SwallowSite));
                }
            });

            ObservingApplicationBuilder observingApp = new(app);
            next(observingApp);
        };
    }

    private static bool IsBodyBearingMethod(string method)
        => string.Equals(method, HttpMethods.Post, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Put, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Patch, StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, HttpMethods.Delete, StringComparison.OrdinalIgnoreCase);

    private static bool IsTextualRequestContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return true;
        }

        return contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> TryReadSeekableRequestBodySnippetAsync(HttpRequest request)
    {
        Stream? body = request.Body;
        if (body is null || !body.CanRead || !body.CanSeek)
        {
            return null;
        }

        long savedPosition = 0;
        try
        {
            savedPosition = body.Position;
            body.Position = 0;

            byte[] buffer = new byte[MaxRequestBodyCaptureBytes];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int bytesRead = await body
                    .ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead))
                    .ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                totalRead += bytesRead;
            }

            if (totalRead <= 0)
            {
                return null;
            }

            string decoded = Encoding.UTF8.GetString(buffer, 0, totalRead)
                .ReplaceLineEndings(" ")
                .Trim();
            if (string.IsNullOrWhiteSpace(decoded))
            {
                return null;
            }

            return decoded.Length <= MaxRequestBodySnippetLength
                ? decoded
                : decoded[..MaxRequestBodySnippetLength];
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[MiddlewareLifecycleStartupFilter] Failed to capture seekable request body snippet for {Method} {Path}: {Message}",
                request.Method,
                request.Path.Value ?? "/",
                ex.Message);
            return null;
        }
        finally
        {
            try
            {
                if (body.CanSeek)
                {
                    body.Position = savedPosition;
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MiddlewareLifecycleStartupFilter] Failed to restore request stream position for {Method} {Path}: {Message}",
                    request.Method,
                    request.Path.Value ?? "/",
                    ex.Message);
            }
        }
    }

    private sealed class ResponseBodySnippetTeeStream(Stream inner, int maxCaptureBytes) : Stream
    {
        private readonly MemoryStream _captured = new(Math.Min(maxCaptureBytes, 1024));
        private int _capturedCount;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public string? TryDecodeCapturedUtf8()
        {
            if (_capturedCount <= 0)
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(_captured.GetBuffer(), 0, _capturedCount);
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MiddlewareLifecycleStartupFilter] Failed to decode captured response body snippet: {Message}",
                    ex.Message);
                return null;
            }
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Capture(buffer.AsSpan(offset, count));
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Capture(buffer);
            inner.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (_capturedCount < maxCaptureBytes)
            {
                _captured.WriteByte(value);
                _capturedCount++;
            }

            inner.WriteByte(value);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Capture(buffer.AsSpan(offset, count));
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Capture(buffer.Span);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        private void Capture(ReadOnlySpan<byte> data)
        {
            int remaining = maxCaptureBytes - _capturedCount;
            if (remaining <= 0 || data.Length == 0)
            {
                return;
            }

            int toCopy = Math.Min(data.Length, remaining);
            _captured.Write(data[..toCopy]);
            _capturedCount += toCopy;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _captured.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class MiddlewareRequestObservationTracker
    {
        internal const string ItemKey = "__Muonroi.SecurityTesting.MiddlewareRequestTracker";

        public string? DownstreamExceptionType { get; private set; }

        public string? DownstreamExceptionMessage { get; private set; }

        public string? TopAppFrame { get; private set; }

        public string? TopThrowingFrame { get; private set; }

        public string? SwallowSite { get; private set; }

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

            TopAppFrame ??= TryExtractTopAppFrame(exception);
            TopThrowingFrame ??= TryExtractTopThrowingFrame(exception);
        }

        public void TryRecordSwallowSite(string swallowSite)
        {
            if (string.IsNullOrEmpty(SwallowSite)
                && !string.IsNullOrEmpty(DownstreamExceptionType)
                && !string.IsNullOrWhiteSpace(swallowSite))
            {
                SwallowSite = swallowSite;
            }
        }

        public static bool HasDownstreamException(HttpContext context)
            => context.Items.TryGetValue(ItemKey, out object? raw)
                && raw is MiddlewareRequestObservationTracker tracker
                && !string.IsNullOrEmpty(tracker.DownstreamExceptionType);

        public static void TryRecordSwallowSite(HttpContext context, string swallowSite)
        {
            if (context.Items.TryGetValue(ItemKey, out object? raw)
                && raw is MiddlewareRequestObservationTracker tracker)
            {
                tracker.TryRecordSwallowSite(swallowSite);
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

        private static string? TryExtractTopAppFrame(Exception exception)
        {
            try
            {
                Exception root = GetRootException(exception);
                string? frame = TryExtractTopAppFrameFromStackTrace(new StackTrace(root, fNeedFileInfo: true));
                if (string.IsNullOrWhiteSpace(frame) && !ReferenceEquals(root, exception))
                {
                    frame = TryExtractTopAppFrameFromStackTrace(new StackTrace(exception, fNeedFileInfo: true));
                }

                return frame;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MiddlewareLifecycleStartupFilter] Failed to extract TopAppFrame from exception {ExceptionType}: {Message}",
                    exception.GetType().Name,
                    ex.Message);
                return null;
            }
        }

        private static string? TryExtractTopThrowingFrame(Exception exception)
        {
            try
            {
                Exception root = GetRootException(exception);
                string? frame = TryExtractFirstNormalizedFrameFromStackTrace(new StackTrace(root, fNeedFileInfo: true));
                if (string.IsNullOrWhiteSpace(frame) && !ReferenceEquals(root, exception))
                {
                    frame = TryExtractFirstNormalizedFrameFromStackTrace(new StackTrace(exception, fNeedFileInfo: true));
                }

                return frame;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MiddlewareLifecycleStartupFilter] Failed to extract TopThrowingFrame from exception {ExceptionType}: {Message}",
                    exception.GetType().Name,
                    ex.Message);
                return null;
            }
        }

        private static string? TryExtractFirstNormalizedFrameFromStackTrace(StackTrace stackTrace)
        {
            StackFrame[]? frames = stackTrace.GetFrames();
            if (frames is null || frames.Length == 0)
            {
                return null;
            }

            foreach (StackFrame frame in frames)
            {
                if (!TryNormalizeStackFrame(frame, out string typeFullName, out string displayMethodName))
                {
                    continue;
                }

                // Skip internal scanner observation wrappers while keeping framework/middleware frames.
                if (typeFullName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                    && !typeFullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
                    && !typeFullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
                {
                    continue;
                }

                string formattedType = typeFullName.Replace('+', '.');
                string? filePath = frame.GetFileName();
                int lineNumber = frame.GetFileLineNumber();
                if (!string.IsNullOrWhiteSpace(filePath) && lineNumber > 0)
                {
                    string fileName = Path.GetFileName(filePath);
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        return $"{formattedType}.{displayMethodName} ({fileName}:{lineNumber})";
                    }
                }

                return $"{formattedType}.{displayMethodName}";
            }

            return null;
        }

        private static Exception GetRootException(Exception exception)
        {
            Exception current = exception;
            int depth = 0;
            while (depth++ < 12)
            {
                if (current is AggregateException agg && agg.InnerExceptions.Count > 0)
                {
                    current = agg.InnerExceptions[0];
                }
                else if (current.InnerException is not null)
                {
                    current = current.InnerException;
                }
                else
                {
                    break;
                }
            }

            return current;
        }

        private static string? TryExtractTopAppFrameFromStackTrace(StackTrace stackTrace)
        {
            StackFrame[]? frames = stackTrace.GetFrames();
            if (frames is null || frames.Length == 0)
            {
                return null;
            }

            foreach (StackFrame frame in frames)
            {
                if (!TryNormalizeStackFrame(frame, out string typeFullName, out string displayMethodName))
                {
                    continue;
                }

                if (IsExcludedFrameworkNamespace(typeFullName))
                {
                    continue;
                }

                string formattedType = typeFullName.Replace('+', '.');
                string? filePath = frame.GetFileName();
                int lineNumber = frame.GetFileLineNumber();
                if (!string.IsNullOrWhiteSpace(filePath) && lineNumber > 0)
                {
                    string fileName = Path.GetFileName(filePath);
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        return $"{formattedType}.{displayMethodName} ({fileName}:{lineNumber})";
                    }
                }

                return $"{formattedType}.{displayMethodName}";
            }

            return null;
        }

        private static bool TryNormalizeStackFrame(
            StackFrame frame,
            out string typeFullName,
            out string displayMethodName)
        {
            typeFullName = string.Empty;
            displayMethodName = string.Empty;

            MethodBase? method = frame.GetMethod();
            if (method is null)
            {
                return false;
            }

            Type? declaringType = method.DeclaringType;
            if (declaringType is null)
            {
                return false;
            }

            displayMethodName = method.Name;
            Type effectiveType = declaringType;

            if (effectiveType.Name.StartsWith('<') && effectiveType.DeclaringType is { } outerType)
            {
                int endAngle = effectiveType.Name.IndexOf('>');
                if (endAngle > 1)
                {
                    displayMethodName = effectiveType.Name[1..endAngle];
                }

                effectiveType = outerType;
            }
            else if (displayMethodName.StartsWith('<'))
            {
                int endAngle = displayMethodName.IndexOf('>');
                if (endAngle > 1)
                {
                    displayMethodName = displayMethodName[1..endAngle];
                }
            }

            while (effectiveType.Name.StartsWith("<>", StringComparison.Ordinal) && effectiveType.DeclaringType is { } parentType)
            {
                effectiveType = parentType;
            }

            typeFullName = effectiveType.FullName ?? effectiveType.Name;
            return !string.IsNullOrWhiteSpace(typeFullName);
        }

        private static bool IsExcludedFrameworkNamespace(string typeFullName)
        {
            if (string.IsNullOrWhiteSpace(typeFullName))
            {
                return true;
            }

            // Preserve test fixture frames inside Muonroi.SecurityTesting.Tests.* while excluding library internals.
            if (typeFullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
            {
                return false;
            }

            return typeFullName.StartsWith("System.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Microsoft.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Grpc.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Calzolari.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Xunit.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Internal.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Autofac.", StringComparison.Ordinal)
                || typeFullName.StartsWith("MediatR.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Serilog.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Newtonsoft.", StringComparison.Ordinal)
                || typeFullName.StartsWith("Castle.", StringComparison.Ordinal);
        }
    }

    private sealed class PipelineRegistrationCounter
    {
        private int _nextId;
        public int Next() => Interlocked.Increment(ref _nextId);
    }

    private sealed class ObservingApplicationBuilder : IApplicationBuilder
    {
        private readonly IApplicationBuilder _inner;
        private readonly PipelineRegistrationCounter _counter;

        public ObservingApplicationBuilder(IApplicationBuilder inner)
            : this(inner, new PipelineRegistrationCounter())
        {
        }

        private ObservingApplicationBuilder(IApplicationBuilder inner, PipelineRegistrationCounter counter)
        {
            _inner = inner;
            _counter = counter;
        }

        public IServiceProvider ApplicationServices
        {
            get => _inner.ApplicationServices;
            set => _inner.ApplicationServices = value;
        }

        public IFeatureCollection ServerFeatures => _inner.ServerFeatures;

        public IDictionary<string, object?> Properties => _inner.Properties;

        public RequestDelegate Build() => _inner.Build();

        public IApplicationBuilder New() => new ObservingApplicationBuilder(_inner.New(), _counter);

        public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware)
        {
            ArgumentNullException.ThrowIfNull(middleware);

            int registrationId = _counter.Next();
            return _inner.Use(next =>
            {
                RequestDelegate component = middleware(next);
                string middlewareLabel = ResolveMiddlewareLabel(middleware, component, registrationId);

                return async httpContext =>
                {
                    bool hadExceptionBefore = MiddlewareRequestObservationTracker.HasDownstreamException(httpContext);
                    try
                    {
                        await component(httpContext).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !httpContext.RequestAborted.IsCancellationRequested)
                    {
                        MiddlewareRequestObservationTracker.RecordDownstreamException(httpContext, ex);
                        throw;
                    }

                    // If component returned normally after an inner middleware/endpoint threw an exception,
                    // THIS exact middleware component is the swallow site where the exception stopped propagating.
                    if (!hadExceptionBefore && MiddlewareRequestObservationTracker.HasDownstreamException(httpContext))
                    {
                        MiddlewareRequestObservationTracker.TryRecordSwallowSite(httpContext, middlewareLabel);
                    }
                };
            });
        }

        private static string ResolveMiddlewareLabel(
            Func<RequestDelegate, RequestDelegate> middleware,
            RequestDelegate component,
            int registrationId)
        {
            try
            {
                // 1. Inspect closure fields of UseMiddlewareExtensions / UseExtensions wrappers to surface the
                //    actual middleware Type (e.g. GlobalExceptionMiddleware) or user inline delegate.
                string? extracted = TryExtractMiddlewareIdentityFromDelegate(middleware)
                    ?? TryExtractMiddlewareIdentityFromDelegate(component);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return $"{extracted}#{registrationId}";
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MiddlewareLifecycleStartupFilter] Failed to resolve middleware label for registration #{RegistrationId}: {Message}",
                    registrationId,
                    ex.Message);
            }

            return $"Middleware#{registrationId}";
        }

        private static string? TryExtractMiddlewareIdentityFromDelegate(Delegate del)
        {
            object? target = del.Target;
            if (target is not null)
            {
                Type targetType = target.GetType();
                string targetFullName = targetType.FullName ?? targetType.Name;

                // ASP.NET Core UseMiddlewareExtensions captures `Type middleware` in a display class;
                // UseExtensions captures user `Func<HttpContext, RequestDelegate, Task>` or `Func<HttpContext, Func<Task>, Task>`.
                if (IsAspNetCoreMiddlewareWrapperType(targetFullName))
                {
                    foreach (FieldInfo field in targetType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        object? val = field.GetValue(target);
                        if (val is Type capturedMiddlewareType
                            && capturedMiddlewareType != typeof(RequestDelegate)
                            && capturedMiddlewareType != typeof(HttpContext))
                        {
                            return (capturedMiddlewareType.FullName ?? capturedMiddlewareType.Name).Replace('+', '.');
                        }

                        if (val is Delegate innerDelegate && !ReferenceEquals(innerDelegate, del))
                        {
                            string? nested = TryExtractMiddlewareIdentityFromDelegate(innerDelegate);
                            if (!string.IsNullOrWhiteSpace(nested))
                            {
                                return nested;
                            }
                        }
                    }
                }
                else
                {
                    return FormatDelegateSite(del.Method);
                }
            }

            MethodInfo method = del.Method;
            string declaringName = method.DeclaringType?.FullName ?? method.DeclaringType?.Name ?? string.Empty;
            if (!IsAspNetCoreMiddlewareWrapperType(declaringName))
            {
                return FormatDelegateSite(method);
            }

            return null;
        }

        private static bool IsAspNetCoreMiddlewareWrapperType(string typeFullName)
            => typeFullName.StartsWith("Microsoft.AspNetCore.Builder.UseMiddlewareExtensions", StringComparison.Ordinal)
                || typeFullName.StartsWith("Microsoft.AspNetCore.Builder.UseExtensions", StringComparison.Ordinal)
                || typeFullName.StartsWith("Microsoft.AspNetCore.Builder.RunExtensions", StringComparison.Ordinal);

        private static string FormatDelegateSite(MethodInfo method)
        {
            Type? declaringType = method.DeclaringType;
            string methodName = method.Name;
            if (declaringType is not null)
            {
                Type effectiveType = declaringType;
                if (effectiveType.Name.StartsWith('<') && effectiveType.DeclaringType is { } outerType)
                {
                    int endAngle = effectiveType.Name.IndexOf('>');
                    if (endAngle > 1)
                    {
                        methodName = effectiveType.Name[1..endAngle];
                    }

                    effectiveType = outerType;
                }

                while (effectiveType.Name.StartsWith("<>", StringComparison.Ordinal) && effectiveType.DeclaringType is { } parentType)
                {
                    effectiveType = parentType;
                }

                string typeName = (effectiveType.FullName ?? effectiveType.Name).Replace('+', '.');
                return $"{typeName}.{methodName}";
            }

            return methodName;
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

    private static readonly AsyncLocal<bool> ChaosFaultInjectionScopeFlag = new();

    /// <summary>
    /// Gets a value indicating whether the current asynchronous execution flow is inside an intentional
    /// chaos fault-injection window (for example <c>MSEC306</c> downstream resilience probes).
    /// </summary>
    public static bool IsInChaosFaultInjectionScope => ChaosFaultInjectionScopeFlag.Value;

    /// <summary>
    /// Marks the current asynchronous execution scope as an intentional chaos fault-injection window so
    /// recorded HTTP 5xx observations are flagged and excluded from unreported-crash reconciliation.
    /// </summary>
    /// <returns>An <see cref="IDisposable"/> handle restoring the prior scope state when disposed.</returns>
    public static IDisposable BeginChaosFaultInjectionScope()
    {
        bool previous = ChaosFaultInjectionScopeFlag.Value;
        ChaosFaultInjectionScopeFlag.Value = true;
        return new ChaosFaultInjectionScopeHandle(previous);
    }

    private sealed class ChaosFaultInjectionScopeHandle(bool previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ChaosFaultInjectionScopeFlag.Value = previous;
            }
        }
    }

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

    /// <summary>
    /// Inspects a JSON HTTP response body (including safely truncated prefixes) to determine whether
    /// an exception-handling middleware emitted a deliberate structured error envelope (for example
    /// <c>{"isSuccess":false,"errorCode":"..."}</c>, <c>{"isSuccess":true,"data":{"isSuccess":false}}</c>,
    /// <c>{"success":false}</c>, <c>{"succeeded":false}</c>, or <c>{"ok":false}</c>) rather than failing
    /// open with a success payload.
    /// </summary>
    /// <param name="responseBody">Captured response body or truncated JSON snippet.</param>
    /// <param name="summary">When this method returns <see langword="true"/>, receives a concise summary of the detected error envelope fields.</param>
    /// <returns><see langword="true"/> when a deliberate structured error envelope is detected; otherwise <see langword="false"/>.</returns>
    public static bool TryDetectStructuredErrorEnvelope(string? responseBody, out string? summary)
        => Runtime.ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(responseBody, out summary);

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

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId)
                || (SecurityEndpointTimeoutGuard.TryGetRegistry(context.HostContext)?.GetTimeoutCount(endpoint.EndpointId) ?? 0) > 0)
            {
                continue;
            }

            string probeUrl = BuildProbeUrl(endpoint);
            bool bleedDetectedForEndpoint = false;

            for (int round = 1; round <= ConcurrentBleedRoundsPerEndpoint && !bleedDetectedForEndpoint; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
                {
                    break;
                }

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

                    Task<ResponseCapture> taskA = SendSynchronizedAsync(context.Client, context.HostContext, endpoint.EndpointId, "AuthorizedOwner", requestA, releaseGate.Task, effectiveLogger, cancellationToken);
                    Task<ResponseCapture> taskB = SendSynchronizedAsync(context.Client, context.HostContext, endpoint.EndpointId, "CrossTenantAttacker", requestB, releaseGate.Task, effectiveLogger, cancellationToken);

                    releaseGate.SetResult(true);

                    ResponseCapture[] results = await Task.WhenAll(taskA, taskB).ConfigureAwait(false);
                    probesExecuted += 2;

                    if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
                    {
                        break;
                    }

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

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId)
                || (SecurityEndpointTimeoutGuard.TryGetRegistry(context.HostContext)?.GetTimeoutCount(endpoint.EndpointId) ?? 0) > 0)
            {
                continue;
            }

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

                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        request,
                        context.HostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC302,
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
        // Map concrete observed paths (e.g. GET /api/HtmlText/-1, GET /api/HtmlText/0) back to their matching
        // route template from context.Graph.Endpoints so AffectedEndpointsCount counts distinct route templates
        // rather than concrete URLs, and representative selection prefers a real API route over fallback paths like /404.
        List<(string EndpointId, string Method, Regex TemplateRegex)> graphRouteMatchers = BuildGraphRouteMatchers(context.Graph);

        Dictionary<string, (MiddlewareLifecycleObservation Observation, bool IsStructuredEnvelope, string? EnvelopeSummary, bool IsMatchedGraphEndpoint)> selectedByEndpoint =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (MiddlewareLifecycleObservation observation in observations.ToList())
        {
            inspected++;

            if (!observation.ExceptionSwallowedToOk)
            {
                continue;
            }

            (string normalizedEndpointId, bool isMatchedGraphEndpoint) = ResolveNormalizedObservedEndpointId(
                observation.Method,
                observation.Path,
                graphRouteMatchers);
            bool isEnvelope = TryDetectStructuredErrorEnvelope(observation.ResponseBodySnippet, out string? envelopeSummary);

            if (!selectedByEndpoint.TryGetValue(normalizedEndpointId, out var existing))
            {
                selectedByEndpoint[normalizedEndpointId] = (observation, isEnvelope, envelopeSummary, isMatchedGraphEndpoint);
            }
            else if (existing.IsStructuredEnvelope && !isEnvelope)
            {
                // Prefer reporting a true fail-open (High) over a structured error envelope (Low) if both occurred.
                selectedByEndpoint[normalizedEndpointId] = (observation, false, null, isMatchedGraphEndpoint || existing.IsMatchedGraphEndpoint);
            }
        }

        // Root-cause deduplication (GAP 110-1): group swallowed-exception observations by the SWALLOW SITE
        // (the middleware component where the exception stopped propagating and turned into HTTP 200 OK),
        // split only by structured-error-envelope (Low) vs true fail-open (High), so one catch-all exception
        // middleware swallowing N different throwing actions produces ONE finding with AffectedEndpointsCount=N,
        // while two separate swallow sites produce two findings.
        Dictionary<(string SwallowSite, bool IsStructuredEnvelope), List<(string EndpointId, MiddlewareLifecycleObservation Observation, bool IsStructuredEnvelope, string? EnvelopeSummary, string ThrowingFrame, string SwallowSite, bool IsMatchedGraphEndpoint)>> groupedBySwallowSite =
            new(SwallowSiteGroupKeyComparer.Instance);

        foreach ((string endpointId, (MiddlewareLifecycleObservation observation, bool isStructuredEnvelope, string? envelopeSummary, bool isMatchedGraphEndpoint)) in selectedByEndpoint)
        {
            string throwingFrame = ResolveRootCauseThrowingFrame(observation);
            string swallowSite = ResolveSwallowSite(observation, throwingFrame);
            (string, bool) groupKey = (swallowSite, isStructuredEnvelope);

            if (!groupedBySwallowSite.TryGetValue(groupKey, out var groupEntries))
            {
                groupEntries = [];
                groupedBySwallowSite[groupKey] = groupEntries;
            }

            groupEntries.Add((endpointId, observation, isStructuredEnvelope, envelopeSummary, throwingFrame, swallowSite, isMatchedGraphEndpoint));
        }

        foreach (((string swallowSite, bool isStructuredEnvelopeGroup), var groupEntries) in groupedBySwallowSite
            .OrderBy(
                static g => g.Value
                    .Select(static e => e.EndpointId)
                    .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                    .First(),
                StringComparer.OrdinalIgnoreCase)
            .ThenBy(static g => g.Key.SwallowSite, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static g => g.Key.IsStructuredEnvelope))
        {
            // Prefer real matched API endpoints (not synthetic/fallback routes like GET /404) as the representative
            // endpoint and first in AffectedEndpoints.
            List<(string EndpointId, MiddlewareLifecycleObservation Observation, bool IsStructuredEnvelope, string? EnvelopeSummary, string ThrowingFrame, string SwallowSite, bool IsMatchedGraphEndpoint)> sortedEntries =
                groupEntries
                    .OrderByDescending(static e => e.IsMatchedGraphEndpoint)
                    .ThenBy(static e => IsSyntheticFallbackPath(e.Observation.Path) ? 1 : 0)
                    .ThenBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var representative = sortedEntries[0];
            string endpointId = representative.EndpointId;
            MiddlewareLifecycleObservation observation = representative.Observation;
            bool isStructuredEnvelope = isStructuredEnvelopeGroup;
            string? envelopeSummary = representative.EnvelopeSummary;
            string throwingFrame = representative.ThrowingFrame;
            int affectedCount = sortedEntries.Count;
            string rootCauseKey = swallowSite;

            string bodySnippet = Truncate(observation.ResponseBodySnippet ?? string.Empty, 512);
            StringBuilder evidence = new();
            evidence.Append("Method=").Append(observation.Method)
                .Append("; Path=").Append(observation.Path)
                .Append("; FinalStatus=").Append(observation.StatusCode)
                .Append("; DownstreamException=").Append(observation.DownstreamExceptionType)
                .Append(": ").Append(observation.DownstreamExceptionMessage)
                .Append("; SwallowSite=").Append(swallowSite)
                .Append("; ThrowingFrame=").Append(throwingFrame)
                .Append("; RootCauseKey=").Append(rootCauseKey)
                .Append("; AffectedEndpointsCount=").Append(affectedCount);

            if (affectedCount > 1)
            {
                const int maxSampleEndpoints = 10;
                List<string> sampleEndpoints = sortedEntries
                    .Take(maxSampleEndpoints)
                    .Select(static e => e.EndpointId)
                    .ToList();
                string suffix = affectedCount > maxSampleEndpoints
                    ? $", ... (+{affectedCount - maxSampleEndpoints} more)"
                    : string.Empty;
                evidence.Append("; AffectedEndpoints=[").Append(string.Join(", ", sampleEndpoints)).Append(suffix).Append(']');
            }

            if (isStructuredEnvelope)
            {
                evidence.Append("; EnvelopeErrorStatus200=True")
                    .Append("; EnvelopeSummary=").Append(envelopeSummary)
                    .Append("; ResponseBodySnippet=").Append(bodySnippet);

                if (!string.IsNullOrWhiteSpace(observation.ProbeId))
                {
                    evidence.Append("; ProbeId=").Append(observation.ProbeId);
                }

                if (!string.IsNullOrWhiteSpace(observation.TraceId))
                {
                    evidence.Append("; TraceId=").Append(observation.TraceId);
                }

                string envelopeMessage = affectedCount == 1
                    ? $"Middleware converted downstream exception '{observation.DownstreamExceptionType}' into a structured error envelope ({envelopeSummary}) with HTTP 200 OK instead of an error HTTP status code."
                    : $"Middleware at '{swallowSite}' converted downstream exceptions (e.g., '{observation.DownstreamExceptionType}') into a structured error envelope ({envelopeSummary}) with HTTP 200 OK across {affectedCount} endpoints (e.g., '{endpointId}') instead of an error HTTP status code.";

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC302,
                    Severity = MSecuritySeverity.Low,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-390",
                    EndpointId = endpointId,
                    LocationType = nameof(MiddlewareLifecycleProbe),
                    LocationMember = "StructuredErrorEnvelopeWithStatus200",
                    Message = envelopeMessage,
                    Evidence = evidence.ToString(),
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
            else
            {
                evidence.Append("; EnvelopeErrorStatus200=False");
                if (!string.IsNullOrEmpty(bodySnippet))
                {
                    evidence.Append("; ResponseBodySnippet=").Append(bodySnippet);
                }

                if (!string.IsNullOrWhiteSpace(observation.ProbeId))
                {
                    evidence.Append("; ProbeId=").Append(observation.ProbeId);
                }

                string swallowedMessage = affectedCount == 1
                    ? $"Middleware pipeline swallowed downstream exception '{observation.DownstreamExceptionType}' and returned HTTP 200 OK for '{endpointId}'. Unhandled errors must fail closed with an error status code."
                    : $"Middleware pipeline at '{swallowSite}' swallowed downstream exceptions (e.g., '{observation.DownstreamExceptionType}') and returned HTTP 200 OK across {affectedCount} endpoints (e.g., '{endpointId}'). Unhandled errors must fail closed with an error status code.";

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
                    Message = swallowedMessage,
                    Evidence = evidence.ToString(),
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        return inspected > 0 ? 1 : 0;
    }

    private static List<(string EndpointId, string Method, Regex TemplateRegex)> BuildGraphRouteMatchers(MApiSecurityGraph? graph)
    {
        List<(string EndpointId, string Method, Regex TemplateRegex)> matchers = [];
        if (graph?.Endpoints is null || graph.Endpoints.Count == 0)
        {
            return matchers;
        }

        // Order more specific templates first (more literal segments before catch-alls/wildcards).
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints
            .OrderByDescending(static e => CountLiteralSegments(e.Transport.RouteTemplate))
            .ThenBy(static e => e.Transport.RouteTemplate?.Length ?? 0))
        {
            if (string.IsNullOrWhiteSpace(ep.EndpointId)
                || string.IsNullOrWhiteSpace(ep.Transport.HttpMethod)
                || string.IsNullOrWhiteSpace(ep.Transport.RouteTemplate))
            {
                continue;
            }

            string normalizedTemplate = "/" + ep.Transport.RouteTemplate.Trim().Trim('/');
            StringBuilder pattern = new("^");
            int idx = 0;
            while (idx < normalizedTemplate.Length)
            {
                int open = normalizedTemplate.IndexOf('{', idx);
                if (open < 0)
                {
                    pattern.Append(Regex.Escape(normalizedTemplate[idx..]));
                    break;
                }

                if (open > idx)
                {
                    pattern.Append(Regex.Escape(normalizedTemplate[idx..open]));
                }

                int close = normalizedTemplate.IndexOf('}', open + 1);
                if (close < 0)
                {
                    pattern.Append(Regex.Escape(normalizedTemplate[open..]));
                    break;
                }

                string token = normalizedTemplate[(open + 1)..close];
                bool isCatchAll = token.StartsWith('*');
                pattern.Append(isCatchAll ? ".+" : "[^/]+");
                idx = close + 1;
            }

            pattern.Append("/?$");
            matchers.Add((
                ep.EndpointId,
                ep.Transport.HttpMethod.Trim(),
                new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled)));
        }

        return matchers;
    }

    private static int CountLiteralSegments(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return 0;
        }

        int count = 0;
        foreach (string seg in routeTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!seg.Contains('{', StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    private static (string EndpointId, bool IsMatchedGraphEndpoint) ResolveNormalizedObservedEndpointId(
        string method,
        string path,
        List<(string EndpointId, string Method, Regex TemplateRegex)> matchers)
    {
        string cleanMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        string cleanPath = string.IsNullOrWhiteSpace(path) ? "/" : path.Split('?', 2)[0];
        if (!cleanPath.StartsWith('/'))
        {
            cleanPath = "/" + cleanPath;
        }

        foreach ((string endpointId, string candidateMethod, Regex regex) in matchers)
        {
            if (string.Equals(candidateMethod, cleanMethod, StringComparison.OrdinalIgnoreCase)
                && regex.IsMatch(cleanPath))
            {
                return (endpointId, true);
            }
        }

        return ($"{cleanMethod} {cleanPath}", false);
    }

    private static bool IsSyntheticFallbackPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string trimmed = path.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(trimmed)
            || string.Equals(trimmed, "/404", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "/error", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("/__msec_", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveSwallowSite(MiddlewareLifecycleObservation observation, string fallbackThrowingFrame)
    {
        if (!string.IsNullOrWhiteSpace(observation.SwallowSite))
        {
            return observation.SwallowSite.Trim();
        }

        string exceptionType = string.IsNullOrWhiteSpace(observation.DownstreamExceptionType)
            ? "UnknownException"
            : observation.DownstreamExceptionType.Trim();
        return $"{exceptionType}@{fallbackThrowingFrame}";
    }

    private sealed class SwallowSiteGroupKeyComparer : IEqualityComparer<(string SwallowSite, bool IsStructuredEnvelope)>
    {
        public static readonly SwallowSiteGroupKeyComparer Instance = new();

        public bool Equals((string SwallowSite, bool IsStructuredEnvelope) x, (string SwallowSite, bool IsStructuredEnvelope) y)
            => x.IsStructuredEnvelope == y.IsStructuredEnvelope
                && string.Equals(x.SwallowSite, y.SwallowSite, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string SwallowSite, bool IsStructuredEnvelope) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SwallowSite ?? string.Empty),
                obj.IsStructuredEnvelope);
    }

    private static string ResolveRootCauseThrowingFrame(MiddlewareLifecycleObservation observation)
    {
        if (!string.IsNullOrWhiteSpace(observation.TopAppFrame))
        {
            return observation.TopAppFrame.Trim();
        }

        if (!string.IsNullOrWhiteSpace(observation.TopThrowingFrame))
        {
            return observation.TopThrowingFrame.Trim();
        }

        return "<unknown>";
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
        ISecurityTestHostContext hostContext,
        string endpointId,
        string persona,
        HttpRequestMessage request,
        Task gate,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await gate.ConfigureAwait(false);
        (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
            .SendAsync(
                client,
                request,
                hostContext,
                endpointId,
                MSecurityRuleIds.MSEC302,
                persona,
                timeoutOverride: null,
                outerCancellationToken: cancellationToken,
                logger: logger)
            .ConfigureAwait(false);

        if (timedOut || maybeResponse is null)
        {
            return new ResponseCapture(StatusCodes.Status408RequestTimeout, string.Empty, []);
        }

        using HttpResponseMessage response = maybeResponse;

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
