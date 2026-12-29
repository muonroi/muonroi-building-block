using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Two-layer process-wide outbound network guard:
/// <list type="number">
/// <item>
/// Layer 1 (Blocking proxy): ref-counted loopback HTTP/CONNECT proxy installed on <see cref="HttpClient.DefaultProxy"/>
/// and <see cref="WebRequest.DefaultWebProxy"/> so default-proxy clients bypassing <c>IHttpClientFactory</c>
/// (raw <see cref="HttpClient"/>, raw <see cref="SocketsHttpHandler"/>, Flurl, etc.) never leave the host machine
/// and are recorded with named reason <see cref="BypassedHttpClientFactoryBlockReason"/>.
/// </item>
/// <item>
/// Layer 2 (Escape monitor): process-wide <see cref="ProcessOutboundEscapeMonitor"/> subscribed to
/// <c>System.Net.Sockets</c> (<c>ConnectStart</c>) and <c>System.Net.Http</c> (<c>RequestStart</c> /
/// <c>RequestHeadersStart</c>) that detects every non-loopback, non-host-configured-DB connection that escapes
/// Layer 1 (raw TCP / SMTP, <c>UseProxy = false</c>, custom <c>Proxy</c>, or pre-used clients including reused
/// keep-alive connections), records <see cref="OutboundEscapedReason"/> with address and endpoint (or
/// <c>"background"</c>), skips the escaping endpoint in all subsequent passes, and invalidates the
/// "nothing left the machine" isolation claim.
/// </item>
/// </list>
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

    /// <summary>
    /// Machine-readable reason recorded on <see cref="SecurityOutboundEscapeRecord.Reason"/> and
    /// <see cref="SecurityOracleVerificationRecord.Reason"/> when an outbound connection escaped the proxy guard.
    /// </summary>
    public const string OutboundEscapedReason = SecurityEndpointTimeoutGuard.OutboundEscapedReason;

    private static readonly object Sync = new();
    private static readonly List<GuardRegistration> ActiveRegistrations = [];
    private static readonly AsyncLocal<GuardRegistration?> CurrentAsyncGuard = new();
    private static readonly AsyncLocal<ConnectCallbackVerificationState?> CurrentConnectVerification = new();
    private static readonly ProcessOutboundProxyRouter Router = new();

    /// <summary>
    /// Scoped monitor used during SSRF connect-time verification (Aspect 4 / A4-5) to observe whether an
    /// application's <see cref="SocketsHttpHandler.ConnectCallback"/> attempted a real TCP socket connect
    /// before rejecting the target, without flagging the verification probe itself as an outbound escape.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public sealed class ConnectCallbackVerificationScope : IDisposable
    {
        private readonly ConnectCallbackVerificationState _state;
        private readonly ConnectCallbackVerificationState? _previous;
        private bool _disposed;

        internal ConnectCallbackVerificationScope(
            ConnectCallbackVerificationState state,
            ConnectCallbackVerificationState? previous)
        {
            _state = state;
            _previous = previous;
        }

        /// <summary>Gets a value indicating whether <c>System.Net.Sockets.ConnectStart</c> fired inside this scope.</summary>
        public bool SocketConnectAttempted => _state.SocketConnectAttempted;

        /// <summary>Gets the last target address passed to <c>ConnectStart</c> inside this scope, if any.</summary>
        public string? LastAttemptedAddress => _state.LastAttemptedAddress;

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentConnectVerification.Value = _previous;
        }
    }

    internal sealed class ConnectCallbackVerificationState
    {
        private int _socketConnectAttempted;
        private volatile string? _lastAttemptedAddress;

        public bool SocketConnectAttempted => Volatile.Read(ref _socketConnectAttempted) != 0;
        public string? LastAttemptedAddress => _lastAttemptedAddress;

        public void MarkSocketConnectAttempted(string address)
        {
            _lastAttemptedAddress = address;
            Interlocked.Exchange(ref _socketConnectAttempted, 1);
        }
    }

    /// <summary>
    /// Begins an async-local connect-callback verification scope for Aspect 4 / A4-5.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static ConnectCallbackVerificationScope BeginConnectCallbackVerificationScope()
    {
        ConnectCallbackVerificationState state = new();
        ConnectCallbackVerificationState? previous = CurrentConnectVerification.Value;
        CurrentConnectVerification.Value = state;
        return new ConnectCallbackVerificationScope(state, previous);
    }

    internal static bool TryConsumeConnectVerificationSocketAttempt(string address)
    {
        ConnectCallbackVerificationState? state = CurrentConnectVerification.Value;
        if (state is null)
        {
            return false;
        }

        state.MarkSocketConnectAttempted(address);
        return true;
    }

    internal static bool IsInsideConnectCallbackVerification => CurrentConnectVerification.Value is not null;

    private static IWebProxy? _previousHttpClientDefaultProxy;
    private static IWebProxy? _previousWebRequestDefaultProxy;
    private static TcpListener? _listener;
    private static CancellationTokenSource? _listenerCts;
    private static ProcessOutboundEscapeMonitor? _escapeMonitor;
    private static Uri? _proxyEndpointUri;

    /// <summary>
    /// Gets a value indicating whether at least one process-wide outbound HTTP guard is currently active.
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
    /// Gets a value indicating whether the lower <c>System.Net.Sockets</c>/<c>System.Net.Http</c> escape monitor
    /// is currently active and subscribed to runtime socket telemetry.
    /// </summary>
    public static bool IsEscapeMonitorActive
    {
        get
        {
            lock (Sync)
            {
                return ActiveRegistrations.Count > 0 && _escapeMonitor?.IsActive == true;
            }
        }
    }

    /// <summary>
    /// Acquires a ref-counted process-wide outbound guard bound to <paramref name="hostContext"/>.
    /// Disposing the returned handle releases this registration and restores previous default proxies once
    /// the last active guard is released.
    /// </summary>
    /// <param name="hostContext">Optional active security host context whose spy and escape list receive records.</param>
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
    /// Acquires a ref-counted process-wide outbound guard bound to an explicit <see cref="SandboxOutboundHttpSpy"/>.
    /// </summary>
    /// <param name="spy">Optional outbound HTTP spy receiving blocked call and escape records.</param>
    /// <param name="hostContext">Optional security host context used to resolve spy, timeout registry, and allowed DB endpoints.</param>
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
                StartGuardLocked(logger);
            }

            ActiveRegistrations.Add(registration);
        }

        if (hostContext is not null)
        {
            hostContext.Properties[SimulationPropertyKeys.OutboundEscapeMonitorActive] = IsEscapeMonitorActive;
            if (!hostContext.Properties.ContainsKey(SimulationPropertyKeys.OutboundEscapedCalls) && spy is not null)
            {
                hostContext.Properties[SimulationPropertyKeys.OutboundEscapedCalls] = spy.EscapedCalls;
            }
        }

        CurrentAsyncGuard.Value = registration;
        return new GuardLease(registration, previousAsync);
    }

    /// <summary>
    /// Refreshes the pre-parsed set of host-configured allowed database/container endpoints for active guards
    /// bound to <paramref name="hostContext"/> without touching <c>IServiceProvider</c> from inside
    /// <see cref="System.Diagnostics.Tracing.EventListener"/> callbacks.
    /// </summary>
    internal static void RefreshAllowedEndpoints(
        ISecurityTestHostContext? hostContext,
        IConfiguration? configuration = null)
    {
        if (hostContext is null)
        {
            return;
        }

        AllowedHostConfiguredEndpoints resolved = AllowedHostConfiguredEndpoints.BuildFromHostContext(
            hostContext,
            configuration);
        lock (Sync)
        {
            foreach (GuardRegistration reg in ActiveRegistrations)
            {
                if (ReferenceEquals(reg.HostContext, hostContext))
                {
                    reg.SetAllowedEndpoints(resolved);
                }
            }
        }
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
        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (IPAddress.IsLoopback(ip))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsAllowedOutboundAddress(IPAddress ip, int port)
    {
        List<GuardRegistration> snapshot;
        lock (Sync)
        {
            snapshot = [.. ActiveRegistrations];
        }

        foreach (GuardRegistration reg in snapshot)
        {
            if (reg.ResolveAllowedEndpoints().IsAllowed(ip, port))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsAllowedOutboundHost(string host, int port)
    {
        List<GuardRegistration> snapshot;
        lock (Sync)
        {
            snapshot = [.. ActiveRegistrations];
        }

        foreach (GuardRegistration reg in snapshot)
        {
            if (reg.ResolveAllowedEndpoints().IsAllowedHost(host, port))
            {
                return true;
            }
        }

        return false;
    }

    internal static void RecordEscape(string address, string transport)
    {
        string? endpointId = SecurityProbeCorrelationContext.CurrentProbeEndpointId;
        string source = !string.IsNullOrWhiteSpace(endpointId) ? endpointId.Trim() : "background";
        string? persona = SecurityProbeCorrelationContext.CurrentProbePersona;
        string? traceId = Activity.Current is { TraceId: var tid } && tid != default
            ? tid.ToString()
            : SecurityProbeCorrelationContext.CurrentProbeTraceId;
        string? correlationId = SecurityProbeCorrelationContext.CurrentProbeCorrelationId;

        SecurityOutboundEscapeRecord record = new(
            Reason: OutboundEscapedReason,
            Address: address,
            Source: source,
            Transport: transport,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            TraceId: traceId,
            CorrelationId: correlationId);

        List<GuardRegistration> targets = ResolveTargetRegistrations();
        HashSet<SandboxOutboundHttpSpy> recordedSpies = [];
        HashSet<ISecurityTestHostContext> recordedHosts = [];

        foreach (GuardRegistration reg in targets)
        {
            SandboxOutboundHttpSpy? spy = reg.ResolveSpy();
            if (spy is not null && recordedSpies.Add(spy))
            {
                spy.RecordEscape(record);
            }

            ISecurityTestHostContext? hostContext = reg.HostContext;
            if (hostContext is not null && recordedHosts.Add(hostContext))
            {
                if (spy is not null)
                {
                    hostContext.Properties[SimulationPropertyKeys.OutboundEscapedCalls] = spy.EscapedCalls;
                }
                else
                {
                    ThreadSafeSandboxList<SecurityOutboundEscapeRecord> list;
                    if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.OutboundEscapedCalls, out object? existingObj)
                        && existingObj is ThreadSafeSandboxList<SecurityOutboundEscapeRecord> existingList)
                    {
                        list = existingList;
                    }
                    else
                    {
                        list = new ThreadSafeSandboxList<SecurityOutboundEscapeRecord>();
                        hostContext.Properties[SimulationPropertyKeys.OutboundEscapedCalls] = list;
                    }

                    list.Add(record);
                }

                if (!string.Equals(source, "background", StringComparison.OrdinalIgnoreCase))
                {
                    _ = SecurityEndpointTimeoutGuard
                        .GetOrCreateRegistry(hostContext)
                        .TryMarkOutboundEscaped(source, address, transport, persona);
                }
            }

            (reg.Logger ?? NullLogger.Instance).LogWarning(
                "[ProcessOutboundHttpGuard] {Reason}: outbound {Transport} to '{Address}' escaped the proxy guard (Source={Source}, TraceId={TraceId}, CorrelationId={CorrelationId}).",
                OutboundEscapedReason,
                transport,
                address,
                source,
                traceId ?? "none",
                correlationId ?? "none");
        }
    }

    private static List<GuardRegistration> ResolveTargetRegistrations()
    {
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

        return targets;
    }

    private static void StartGuardLocked(ILogger? logger)
    {
        // Attach the EventListener BEFORE opening the loopback TcpListener so System.Net.Sockets
        // EventSource creation is guaranteed to be subscribed immediately.
        ProcessOutboundEscapeMonitor monitor = new();

        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Server.NoDelay = true;
        listener.Start();

        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        CancellationTokenSource cts = new();

        _escapeMonitor = monitor;
        _listener = listener;
        _listenerCts = cts;
        _proxyEndpointUri = new Uri($"http://127.0.0.1:{port}/");

        _previousHttpClientDefaultProxy = HttpClient.DefaultProxy;
        _previousWebRequestDefaultProxy = WebRequest.DefaultWebProxy;
        HttpClient.DefaultProxy = Router;
        WebRequest.DefaultWebProxy = Router;

        _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);

        (logger ?? NullLogger.Instance).LogDebug(
            "[ProcessOutboundHttpGuard] Started process-wide loopback outbound block proxy on {ProxyUri} with EscapeMonitorActive={MonitorActive}.",
            _proxyEndpointUri,
            monitor.IsActive);
    }

    private static void Release(GuardRegistration registration)
    {
        TcpListener? listenerToStop = null;
        CancellationTokenSource? ctsToCancel = null;
        ProcessOutboundEscapeMonitor? monitorToDispose = null;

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
                monitorToDispose = _escapeMonitor;
                _listener = null;
                _listenerCts = null;
                _escapeMonitor = null;
                _proxyEndpointUri = null;
            }
        }

        if (monitorToDispose is not null)
        {
            try
            {
                monitorToDispose.Dispose();
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ProcessOutboundHttpGuard] Error disposing outbound escape monitor: {Message}",
                    ex.Message);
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

        List<GuardRegistration> targets = ResolveTargetRegistrations();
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
        private volatile AllowedHostConfiguredEndpoints _allowedEndpoints;

        public GuardRegistration(
            SandboxOutboundHttpSpy? explicitSpy,
            ISecurityTestHostContext? hostContext,
            ILogger? logger)
        {
            _explicitSpy = explicitSpy;
            HostContext = hostContext;
            Logger = logger;
            // Read only already-published hostContext.Properties here; NEVER invoke hostContext.Services
            // from inside EventListener callbacks to avoid deadlocking WebApplicationFactory.EnsureServer().
            _allowedEndpoints = AllowedHostConfiguredEndpoints.BuildFromPropertiesOnly(hostContext);
        }

        public ISecurityTestHostContext? HostContext { get; }

        public ILogger? Logger { get; }

        public SandboxOutboundHttpSpy? ResolveSpy() => _explicitSpy;

        public AllowedHostConfiguredEndpoints ResolveAllowedEndpoints() => _allowedEndpoints;

        public void SetAllowedEndpoints(AllowedHostConfiguredEndpoints endpoints)
        {
            _allowedEndpoints = endpoints;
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
            ProcessOutboundEscapeMonitor? monitor;
            lock (Sync)
            {
                proxyUri = ActiveRegistrations.Count > 0 ? _proxyEndpointUri : null;
                fallback = _previousHttpClientDefaultProxy;
                monitor = _escapeMonitor;
            }

            if (proxyUri is null || !IsExternalHttpTarget(destination))
            {
                return fallback is not null && !ReferenceEquals(fallback, this)
                    ? fallback.GetProxy(destination)
                    : destination;
            }

            monitor?.MarkCurrentHttpBlockedByProxy(destination);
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
