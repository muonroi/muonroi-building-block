using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Process-wide loopback HTTP/CONNECT block proxy installed on <see cref="HttpClient.DefaultProxy"/> and
/// <see cref="WebRequest.DefaultWebProxy"/> for the duration of a security audit so external outbound calls
/// that bypass <c>IHttpClientFactory</c> (such as raw <see cref="HttpClient"/>, raw <see cref="SocketsHttpHandler"/>,
/// or third-party HTTP wrappers) never leave the host machine and are recorded with a named reason.
/// Loopback addresses (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>) are bypassed so local test servers,
/// mesh peers, and Testcontainers continue operating normally.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class ProcessOutboundHttpGuard
{
    /// <summary>
    /// Machine-readable reason recorded on <see cref="SandboxOutboundHttpRequestRecord.BlockReason"/> and
    /// <see cref="SecurityBlockedOutboundCallRecord.Reason"/> when an external HTTP/HTTPS call bypassed
    /// <c>IHttpClientFactory</c> and was blocked by the process-wide loopback proxy.
    /// </summary>
    public const string BypassedHttpClientFactoryBlockReason = "BypassedHttpClientFactoryBlockedByProcessProxy";

    private static readonly object Sync = new();
    private static readonly List<GuardRegistration> ActiveRegistrations = [];
    private static readonly AsyncLocal<GuardRegistration?> CurrentAsyncGuard = new();
    private static readonly ProcessOutboundProxyRouter Router = new();

    private static IWebProxy? _previousHttpClientDefaultProxy;
    private static IWebProxy? _previousWebRequestDefaultProxy;
    private static TcpListener? _listener;
    private static CancellationTokenSource? _listenerCts;
    private static Uri? _proxyEndpointUri;

    /// <summary>
    /// Gets a value indicating whether at least one process-wide outbound HTTP block guard is currently active.
    /// </summary>
    public static bool IsActive
    {
        get
        {
            lock (Sync)
            {
                return ActiveRegistrations.Count > 0;
            }
        }
    }

    /// <summary>
    /// Acquires a ref-counted process-wide outbound HTTP block guard bound to <paramref name="hostContext"/>.
    /// Disposing the returned handle releases this registration and restores previous default proxies once
    /// the last active guard is released.
    /// </summary>
    /// <param name="hostContext">Optional active security host context whose <see cref="SandboxOutboundHttpSpy"/> receives blocked call records.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <returns>An <see cref="IDisposable"/> handle that releases the guard.</returns>
    public static IDisposable Acquire(
        ISecurityTestHostContext? hostContext,
        ILogger? logger = null)
    {
        SandboxOutboundHttpSpy? spy = hostContext?.Services?.GetService<SandboxOutboundHttpSpy>();
        return Acquire(spy, hostContext, logger);
    }

    /// <summary>
    /// Acquires a ref-counted process-wide outbound HTTP block guard bound to an explicit <see cref="SandboxOutboundHttpSpy"/>.
    /// </summary>
    /// <param name="spy">Optional outbound HTTP spy receiving blocked call records.</param>
    /// <param name="hostContext">Optional security host context used to resolve a spy lazily if <paramref name="spy"/> is <see langword="null"/>.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <returns>An <see cref="IDisposable"/> handle that releases the guard.</returns>
    public static IDisposable Acquire(
        SandboxOutboundHttpSpy? spy,
        ISecurityTestHostContext? hostContext = null,
        ILogger? logger = null)
    {
        GuardRegistration registration = new(spy, hostContext, logger);
        GuardRegistration? previousAsync = CurrentAsyncGuard.Value;

        lock (Sync)
        {
            if (ActiveRegistrations.Count == 0)
            {
                StartProxyLocked(logger);
            }

            ActiveRegistrations.Add(registration);
        }

        CurrentAsyncGuard.Value = registration;
        return new GuardLease(registration, previousAsync);
    }

    internal static bool IsExternalHttpTarget(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return false;
        }

        string host = uri.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip))
        {
            return false;
        }

        return true;
    }

    private static void StartProxyLocked(ILogger? logger)
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Server.NoDelay = true;
        listener.Start();

        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        CancellationTokenSource cts = new();

        _listener = listener;
        _listenerCts = cts;
        _proxyEndpointUri = new Uri($"http://127.0.0.1:{port}/");

        _previousHttpClientDefaultProxy = HttpClient.DefaultProxy;
        _previousWebRequestDefaultProxy = WebRequest.DefaultWebProxy;
        HttpClient.DefaultProxy = Router;
        WebRequest.DefaultWebProxy = Router;

        _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);

        (logger ?? NullLogger.Instance).LogDebug(
            "[ProcessOutboundHttpGuard] Started process-wide loopback outbound block proxy on {ProxyUri}.",
            _proxyEndpointUri);
    }

    private static void Release(GuardRegistration registration)
    {
        TcpListener? listenerToStop = null;
        CancellationTokenSource? ctsToCancel = null;

        lock (Sync)
        {
            _ = ActiveRegistrations.Remove(registration);
            if (ActiveRegistrations.Count == 0)
            {
                if (_previousHttpClientDefaultProxy is not null)
                {
                    HttpClient.DefaultProxy = _previousHttpClientDefaultProxy;
                }

                WebRequest.DefaultWebProxy = _previousWebRequestDefaultProxy;

                listenerToStop = _listener;
                ctsToCancel = _listenerCts;
                _listener = null;
                _listenerCts = null;
                _proxyEndpointUri = null;
            }
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Proxy cancellation token source already disposed during shutdown.");
            }
        }

        if (listenerToStop is not null)
        {
            try
            {
                listenerToStop.Stop();
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Error stopping loopback outbound block proxy listener: {Message}",
                    ex.Message);
            }
        }

        ctsToCancel?.Dispose();
    }

    private static void RecordBlockedTarget(Uri destination)
    {
        string method = string.Equals(destination.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? "HTTPS"
            : "HTTP";

        string? traceId = Activity.Current is { TraceId: var tid } && tid != default
            ? tid.ToString()
            : SecurityProbeCorrelationContext.CurrentProbeTraceId;
        string? correlationId = SecurityProbeCorrelationContext.CurrentProbeCorrelationId;

        GuardRegistration? asyncRegistration = CurrentAsyncGuard.Value;
        List<GuardRegistration> targets = [];
        lock (Sync)
        {
            if (asyncRegistration is not null && ActiveRegistrations.Contains(asyncRegistration))
            {
                targets.Add(asyncRegistration);
            }
            else
            {
                targets.AddRange(ActiveRegistrations);
            }
        }

        HashSet<SandboxOutboundHttpSpy> recordedSpies = [];
        foreach (GuardRegistration reg in targets)
        {
            SandboxOutboundHttpSpy? spy = reg.ResolveSpy();
            if (spy is not null && recordedSpies.Add(spy))
            {
                spy.Record(
                    method,
                    destination,
                    traceId: traceId,
                    wasBlocked: true,
                    correlationId: correlationId,
                    blockReason: BypassedHttpClientFactoryBlockReason);
            }

            (reg.Logger ?? NullLogger.Instance).LogWarning(
                "[ProcessOutboundHttpGuard] Blocked external outbound call bypassing IHttpClientFactory: {Method} {Uri} (Reason={Reason}, TraceId={TraceId}, CorrelationId={CorrelationId}).",
                method,
                SanitizeUriForLog(destination),
                BypassedHttpClientFactoryBlockReason,
                traceId ?? "none",
                correlationId ?? "none");
        }
    }

    private static string SanitizeUriForLog(Uri uri)
    {
        try
        {
            return uri.GetLeftPart(UriPartial.Path);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ProcessOutboundHttpGuard] Could not strip query from blocked URI '{Original}': {Message}",
                uri.OriginalString,
                ex.Message);
            return uri.OriginalString;
        }
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Loopback proxy accept loop exited after listener disposal.");
                break;
            }
            catch (SocketException ex) when (cancellationToken.IsCancellationRequested)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Loopback proxy listener socket closed during shutdown: {Message}",
                    ex.Message);
                break;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Loopback proxy accept loop error: {Message}",
                    ex.Message);
                continue;
            }

            if (client is not null)
            {
                _ = Task.Run(() => HandleProxyClientAsync(client, cancellationToken), CancellationToken.None);
            }
        }
    }

    private static async Task HandleProxyClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();
                using CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ioCts.CancelAfter(TimeSpan.FromSeconds(2));

                string requestLine = await ReadRequestLineAsync(stream, ioCts.Token).ConfigureAwait(false);
                string targetDisplay = ExtractRequestTarget(requestLine);

                string jsonBody = JsonSerializer.Serialize(new
                {
                    sandboxBlocked = true,
                    reason = BypassedHttpClientFactoryBlockReason,
                    target = targetDisplay
                });
                byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
                string headerBlock =
                    "HTTP/1.1 403 Forbidden\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Connection: close\r\n" +
                    "\r\n";
                byte[] headerBytes = Encoding.ASCII.GetBytes(headerBlock);

                await stream.WriteAsync(headerBytes, ioCts.Token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, ioCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(ioCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ProcessOutboundHttpGuard] Proxy client connection canceled while rejecting outbound request.");
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ProcessOutboundHttpGuard] Proxy client handler completed with transport error: {Message}",
                ex.Message);
        }
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        int totalRead = 0;

        while (totalRead < buffer.Length)
        {
            int read = await stream
                .ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            totalRead += read;
            ReadOnlySpan<byte> span = buffer.AsSpan(0, totalRead);
            if (span.IndexOf("\r\n\r\n"u8) >= 0 || span.IndexOf("\n\n"u8) >= 0)
            {
                break;
            }
        }

        if (totalRead == 0)
        {
            return string.Empty;
        }

        string raw = Encoding.ASCII.GetString(buffer, 0, totalRead);
        int lineEnd = raw.IndexOfAny(['\r', '\n']);
        return lineEnd >= 0 ? raw[..lineEnd] : raw;
    }

    private static string ExtractRequestTarget(string requestLine)
    {
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return "unknown";
        }

        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[1] : requestLine;
    }

    private sealed class GuardRegistration
    {
        private readonly SandboxOutboundHttpSpy? _explicitSpy;
        private readonly ISecurityTestHostContext? _hostContext;

        public GuardRegistration(
            SandboxOutboundHttpSpy? explicitSpy,
            ISecurityTestHostContext? hostContext,
            ILogger? logger)
        {
            _explicitSpy = explicitSpy;
            _hostContext = hostContext;
            Logger = logger;
        }

        public ILogger? Logger { get; }

        public SandboxOutboundHttpSpy? ResolveSpy()
        {
            if (_explicitSpy is not null)
            {
                return _explicitSpy;
            }

            try
            {
                return _hostContext?.Services?.GetService<SandboxOutboundHttpSpy>();
            }
            catch (ObjectDisposedException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Host service provider was disposed before resolving SandboxOutboundHttpSpy.");
                return null;
            }
        }
    }

    private sealed class GuardLease : IDisposable
    {
        private readonly GuardRegistration? _previousAsync;
        private GuardRegistration? _registration;

        public GuardLease(GuardRegistration registration, GuardRegistration? previousAsync)
        {
            _registration = registration;
            _previousAsync = previousAsync;
        }

        public void Dispose()
        {
            GuardRegistration? registration = Interlocked.Exchange(ref _registration, null);
            if (registration is null)
            {
                return;
            }

            if (ReferenceEquals(CurrentAsyncGuard.Value, registration))
            {
                CurrentAsyncGuard.Value = _previousAsync;
            }

            Release(registration);
        }
    }

    private sealed class ProcessOutboundProxyRouter : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination)
        {
            Uri? proxyUri;
            IWebProxy? fallback;
            lock (Sync)
            {
                proxyUri = ActiveRegistrations.Count > 0 ? _proxyEndpointUri : null;
                fallback = _previousHttpClientDefaultProxy;
            }

            if (proxyUri is null || !IsExternalHttpTarget(destination))
            {
                return fallback is not null && !ReferenceEquals(fallback, this)
                    ? fallback.GetProxy(destination)
                    : destination;
            }

            RecordBlockedTarget(destination);
            return proxyUri;
        }

        public bool IsBypassed(Uri host)
        {
            bool active;
            IWebProxy? fallback;
            lock (Sync)
            {
                active = ActiveRegistrations.Count > 0 && _proxyEndpointUri is not null;
                fallback = _previousHttpClientDefaultProxy;
            }

            if (!active)
            {
                return fallback is null || ReferenceEquals(fallback, this) || fallback.IsBypassed(host);
            }

            return !IsExternalHttpTarget(host);
        }
    }
}
