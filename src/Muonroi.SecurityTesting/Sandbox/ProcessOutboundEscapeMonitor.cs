using System.Data.Common;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Sockets;
using Muonroi.SecurityTesting.Hosting;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Process-wide <see cref="EventListener"/> subscribed to <c>System.Net.Sockets</c> (<c>ConnectStart</c>) and
/// <c>System.Net.Http</c> (<c>RequestStart</c> / <c>RequestHeadersStart</c> / <c>RequestStop</c> / <c>RequestFailed</c>)
/// to detect outbound connections that escape the Layer-1 loopback HTTP/CONNECT proxy (for example raw TCP / SMTP,
/// <c>SocketsHttpHandler { UseProxy = false }</c>, custom <c>Proxy</c>, or pre-used <c>HttpClient</c> instances
/// including reused keep-alive sockets).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class ProcessOutboundEscapeMonitor : EventListener
{
    private const string SocketsEventSourceName = "System.Net.Sockets";
    private const string HttpEventSourceName = "System.Net.Http";

    private sealed class PendingHttpRequest
    {
        private int _blockedByProxy;
        private int _recordedAsEscape;

        public PendingHttpRequest(string address, string host, int port)
        {
            Address = address;
            Host = host;
            Port = port;
        }

        public string Address { get; }
        public string Host { get; }
        public int Port { get; }
        public bool IsBlockedByProxy => Volatile.Read(ref _blockedByProxy) != 0;

        public void MarkBlockedByProxy() => Interlocked.Exchange(ref _blockedByProxy, 1);

        public bool TryMarkRecordedAsEscape() => Interlocked.Exchange(ref _recordedAsEscape, 1) == 0;
    }

    private readonly ConcurrentDictionary<Guid, PendingHttpRequest> _pendingHttpByActivity = new();
    private readonly AsyncLocal<PendingHttpRequest?> _currentPendingHttp = new();

    private volatile bool _isDisposed;
    private volatile bool _socketsSubscribed;
    private volatile bool _httpSubscribed;

    /// <summary>
    /// Gets a value indicating whether the monitor is active and subscribed to runtime socket telemetry.
    /// </summary>
    public bool IsActive => !_isDisposed && (_socketsSubscribed || _httpSubscribed);

    /// <summary>
    /// Marks the currently executing HTTP request (when intercepted by Layer-1 <see cref="ProcessOutboundHttpGuard"/>)
    /// as proxy-blocked so <c>System.Net.Http</c> telemetry does not misclassify a blocked request as an escape.
    /// </summary>
    public void MarkCurrentHttpBlockedByProxy(Uri destination)
    {
        if (_isDisposed || destination is null)
        {
            return;
        }

        PendingHttpRequest? current = _currentPendingHttp.Value;
        if (current is not null
            && string.Equals(current.Host, destination.Host, StringComparison.OrdinalIgnoreCase))
        {
            current.MarkBlockedByProxy();
        }

        Guid activityId = EventSource.CurrentThreadActivityId;
        if (activityId != Guid.Empty
            && _pendingHttpByActivity.TryGetValue(activityId, out PendingHttpRequest? byActivity)
            && string.Equals(byActivity.Host, destination.Host, StringComparison.OrdinalIgnoreCase))
        {
            byActivity.MarkBlockedByProxy();
        }
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        base.OnEventSourceCreated(eventSource);
        if (_isDisposed || eventSource is null)
        {
            return;
        }

        if (string.Equals(eventSource.Name, SocketsEventSourceName, StringComparison.Ordinal))
        {
            EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
            _socketsSubscribed = true;
        }
        else if (string.Equals(eventSource.Name, HttpEventSourceName, StringComparison.Ordinal))
        {
            EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
            _httpSubscribed = true;
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (_isDisposed || eventData is null || !ProcessOutboundHttpGuard.IsActive)
        {
            return;
        }

        string? sourceName = eventData.EventSource?.Name;
        if (string.Equals(sourceName, SocketsEventSourceName, StringComparison.Ordinal))
        {
            HandleSocketEvent(eventData);
        }
        else if (string.Equals(sourceName, HttpEventSourceName, StringComparison.Ordinal))
        {
            HandleHttpEvent(eventData);
        }
    }

    private void HandleSocketEvent(EventWrittenEventArgs eventData)
    {
        if (!string.Equals(eventData.EventName, "ConnectStart", StringComparison.Ordinal)
            && eventData.EventId != 1)
        {
            return;
        }

        string? rawAddress = eventData.Payload is { Count: > 0 } ? eventData.Payload[0] as string : null;
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return;
        }

        if (!TryParseSocketAddress(rawAddress, out IPAddress? ip, out int port) || ip is null)
        {
            return;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        string formatted = ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{ip}]:{port}"
            : $"{ip}:{port}";

        // Aspect 4 (A4-5): If we are inside an intentional SSRF ConnectCallback verification probe,
        // record that the app's ConnectCallback permitted execution to reach Socket.ConnectStart
        // without flagging the verification probe itself as an OutboundEscaped abort.
        if (ProcessOutboundHttpGuard.TryConsumeConnectVerificationSocketAttempt(formatted))
        {
            MarkActivePendingHttpAsRecordedEscape(eventData.ActivityId);
            return;
        }

        if (IPAddress.IsLoopback(ip) || ProcessOutboundHttpGuard.IsAllowedOutboundAddress(ip, port))
        {
            return;
        }

        // Prevent duplicate HTTP escape reporting when both ConnectStart and RequestHeadersStart fire for the same call.
        MarkActivePendingHttpAsRecordedEscape(eventData.ActivityId);

        ProcessOutboundHttpGuard.RecordEscape(formatted, transport: "SocketConnect");
    }

    private void HandleHttpEvent(EventWrittenEventArgs eventData)
    {
        string? eventName = eventData.EventName;
        if (string.Equals(eventName, "RequestStart", StringComparison.Ordinal))
        {
            if (eventData.Payload is not { Count: >= 3 })
            {
                return;
            }

            string scheme = eventData.Payload[0]?.ToString() ?? "http";
            string host = eventData.Payload[1]?.ToString() ?? string.Empty;
            int port = eventData.Payload[2] is int p ? p : (int.TryParse(eventData.Payload[2]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) ? parsedPort : 0);
            string pathAndQuery = eventData.Payload.Count >= 4 ? (eventData.Payload[3]?.ToString() ?? string.Empty) : string.Empty;

            if (string.IsNullOrWhiteSpace(host)
                || IsLoopbackHost(host)
                || ProcessOutboundHttpGuard.IsAllowedOutboundHost(host, port))
            {
                return;
            }

            string pathOnly = StripQueryFromPath(pathAndQuery);
            string sanitizedAddress = port > 0
                ? $"{scheme}://{host}:{port}{pathOnly}"
                : $"{scheme}://{host}{pathOnly}";
            PendingHttpRequest pending = new(sanitizedAddress, host, port);
            _currentPendingHttp.Value = pending;
            if (eventData.ActivityId != Guid.Empty)
            {
                _pendingHttpByActivity[eventData.ActivityId] = pending;
            }

            return;
        }

        if (string.Equals(eventName, "RequestHeadersStart", StringComparison.Ordinal))
        {
            if (ProcessOutboundHttpGuard.IsInsideConnectCallbackVerification)
            {
                return;
            }

            PendingHttpRequest? pending = ResolvePendingHttp(eventData.ActivityId);
            if (pending is not null
                && !pending.IsBlockedByProxy
                && pending.TryMarkRecordedAsEscape())
            {
                ProcessOutboundHttpGuard.RecordEscape(pending.Address, transport: "HttpRequest");
            }

            return;
        }

        if (string.Equals(eventName, "RequestStop", StringComparison.Ordinal)
            || string.Equals(eventName, "RequestFailed", StringComparison.Ordinal))
        {
            if (eventData.ActivityId != Guid.Empty
                && _pendingHttpByActivity.TryRemove(eventData.ActivityId, out PendingHttpRequest? removed))
            {
                if (ReferenceEquals(_currentPendingHttp.Value, removed))
                {
                    _currentPendingHttp.Value = null;
                }
            }
        }
    }

    private PendingHttpRequest? ResolvePendingHttp(Guid activityId)
    {
        if (activityId != Guid.Empty
            && _pendingHttpByActivity.TryGetValue(activityId, out PendingHttpRequest? byActivity))
        {
            return byActivity;
        }

        return _currentPendingHttp.Value;
    }

    private void MarkActivePendingHttpAsRecordedEscape(Guid activityId)
    {
        if (activityId != Guid.Empty
            && _pendingHttpByActivity.TryGetValue(activityId, out PendingHttpRequest? byActivity))
        {
            _ = byActivity.TryMarkRecordedAsEscape();
        }

        PendingHttpRequest? current = _currentPendingHttp.Value;
        if (current is not null)
        {
            _ = current.TryMarkRecordedAsEscape();
        }
    }

    internal static bool IsLoopbackHost(string host)
    {
        string trimmed = host.Trim().Trim('[', ']');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(trimmed, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    internal static bool TryParseSocketAddress(string raw, out IPAddress? ip, out int port)
    {
        ip = null;
        port = 0;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();

        // Standard .NET SocketAddress.ToString() format:
        // "InterNetwork:16:{p_hi,p_lo,b0,b1,b2,b3,0,0,0,0,0,0,0,0}"
        // "InterNetworkV6:28:{p_hi,p_lo,f0,f1,f2,f3,ip0..ip15,s0..s3}"
        int openBrace = trimmed.IndexOf('{');
        int closeBrace = trimmed.LastIndexOf('}');
        if (openBrace > 0 && closeBrace > openBrace)
        {
            string header = trimmed[..openBrace];
            string byteList = trimmed[(openBrace + 1)..closeBrace];
            string[] parts = byteList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            byte[] bytes = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!byte.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes[i]))
                {
                    return false;
                }
            }

            if (header.StartsWith("InterNetworkV6:", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 22)
            {
                port = (bytes[0] << 8) | bytes[1];
                byte[] addrBytes = new byte[16];
                Array.Copy(bytes, 6, addrBytes, 0, 16);
                ip = new IPAddress(addrBytes);
                return true;
            }

            if (header.StartsWith("InterNetwork:", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 6)
            {
                port = (bytes[0] << 8) | bytes[1];
                ip = new IPAddress([bytes[2], bytes[3], bytes[4], bytes[5]]);
                return true;
            }
        }

        // Fallback: direct IPEndPoint string ("192.168.1.5:8080" or "[::1]:8080").
        if (IPEndPoint.TryParse(trimmed, out IPEndPoint? endpoint))
        {
            ip = endpoint.Address;
            port = endpoint.Port;
            return true;
        }

        return false;
    }

    private static string StripQueryFromPath(string pathAndQuery)
    {
        if (string.IsNullOrWhiteSpace(pathAndQuery))
        {
            return string.Empty;
        }

        int qIdx = pathAndQuery.IndexOf('?');
        return qIdx >= 0 ? pathAndQuery[..qIdx] : pathAndQuery;
    }

    public override void Dispose()
    {
        _isDisposed = true;
        _pendingHttpByActivity.Clear();
        base.Dispose();
    }
}

/// <summary>
/// Dynamic set of non-loopback network endpoints (databases and containers) extracted strictly from the host's
/// resolved configuration and <see cref="SecurityContainerDatabaseMetadata"/> (never a hardcoded allowlist).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class AllowedHostConfiguredEndpoints
{
    private static readonly string[] ConnectionStringHostKeys =
    [
        "Host",
        "Server",
        "Data Source",
        "Address",
        "Addr",
        "Network Address"
    ];

    private readonly HashSet<(IPAddress Address, int? Port)> _allowedIps = [];
    private readonly HashSet<(string Host, int? Port)> _allowedHosts = [];

    public bool IsAllowed(IPAddress ip, int port)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        foreach ((IPAddress allowedIp, int? allowedPort) in _allowedIps)
        {
            if (allowedIp.Equals(ip) && (!allowedPort.HasValue || allowedPort.Value == port))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsAllowedHost(string host, int port)
    {
        string normalized = host.Trim().Trim('[', ']');
        if (IPAddress.TryParse(normalized, out IPAddress? parsedIp) && IsAllowed(parsedIp, port))
        {
            return true;
        }

        foreach ((string allowedHost, int? allowedPort) in _allowedHosts)
        {
            if (string.Equals(allowedHost, normalized, StringComparison.OrdinalIgnoreCase)
                && (!allowedPort.HasValue || allowedPort.Value == port))
            {
                return true;
            }
        }

        return false;
    }

    public static AllowedHostConfiguredEndpoints BuildFromPropertiesOnly(ISecurityTestHostContext? hostContext)
    {
        AllowedHostConfiguredEndpoints set = new();
        if (hostContext is null)
        {
            return set;
        }

        if (hostContext.Properties.TryGetValue(SecurityDatabaseProviderHelper.ContainerDatabaseMetadataPropertyKey, out object? rawMeta)
            && rawMeta is SecurityContainerDatabaseMetadata meta)
        {
            set.AddFromConnectionString(meta.ConnectionString);
            foreach ((_, string dbConn) in meta.DistinctDatabases)
            {
                set.AddFromConnectionString(dbConn);
            }
        }

        return set;
    }

    public static AllowedHostConfiguredEndpoints BuildFromHostContext(
        ISecurityTestHostContext? hostContext,
        IConfiguration? explicitConfiguration = null)
    {
        AllowedHostConfiguredEndpoints set = BuildFromPropertiesOnly(hostContext);
        if (hostContext is null && explicitConfiguration is null)
        {
            return set;
        }

        try
        {
            IConfiguration? config = explicitConfiguration ?? hostContext?.Services?.GetService<IConfiguration>();
            if (config is not null)
            {
                foreach (IConfigurationSection child in config.GetSection("ConnectionStrings").GetChildren())
                {
                    if (!string.IsNullOrWhiteSpace(child.Value))
                    {
                        set.AddFromConnectionString(child.Value);
                    }
                }
            }
        }
        catch (ObjectDisposedException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[AllowedHostConfiguredEndpoints] Host service provider disposed while reading ConnectionStrings.");
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[AllowedHostConfiguredEndpoints] Failed reading ConnectionStrings from host configuration: {Message}",
                ex.Message);
        }

        return set;
    }

    internal void AddFromConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        string trimmed = connectionString.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            int? uriPort = uri.IsDefaultPort ? null : uri.Port;
            AddEndpoint(uri.Host, uriPort);
            return;
        }

        try
        {
            DbConnectionStringBuilder builder = new() { ConnectionString = trimmed };
            int? explicitPort = null;
            if (builder.TryGetValue("Port", out object? rawPort)
                && int.TryParse(rawPort?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)
                && p > 0)
            {
                explicitPort = p;
            }

            foreach (string key in ConnectionStringHostKeys)
            {
                if (!builder.TryGetValue(key, out object? rawHost) || rawHost is null)
                {
                    continue;
                }

                string hostSpec = rawHost.ToString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(hostSpec))
                {
                    continue;
                }

                // Skip file-based SQLite / local pipe paths.
                if (hostSpec.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                    || hostSpec.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                    || hostSpec.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                    || hostSpec.Contains('\\', StringComparison.Ordinal)
                    || hostSpec.Contains('/', StringComparison.Ordinal))
                {
                    continue;
                }

                ParseHostAndPortSpec(hostSpec, explicitPort);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[AllowedHostConfiguredEndpoints] Could not parse connection string for allowed DB endpoint extraction: {Message}",
                ex.Message);
        }
    }

    private void ParseHostAndPortSpec(string hostSpec, int? fallbackPort)
    {
        string spec = hostSpec.Trim();
        if (spec.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec[4..].Trim();
        }

        // Multiple comma-separated hosts or SQL Server "host,port" syntax.
        int commaIdx = spec.LastIndexOf(',');
        if (commaIdx > 0 && int.TryParse(spec[(commaIdx + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sqlPort))
        {
            AddEndpoint(spec[..commaIdx].Trim(), sqlPort);
            return;
        }

        // Bracketed IPv6 "[::1]:5432"
        if (spec.StartsWith('['))
        {
            int close = spec.IndexOf(']');
            if (close > 1)
            {
                string v6Host = spec[1..close];
                int? v6Port = fallbackPort;
                if (close + 1 < spec.Length && spec[close + 1] == ':'
                    && int.TryParse(spec[(close + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedV6Port))
                {
                    v6Port = parsedV6Port;
                }

                AddEndpoint(v6Host, v6Port);
                return;
            }
        }

        int colonIdx = spec.LastIndexOf(':');
        if (colonIdx > 0 && spec.IndexOf(':') == colonIdx
            && int.TryParse(spec[(colonIdx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort))
        {
            AddEndpoint(spec[..colonIdx].Trim(), parsedPort);
            return;
        }

        AddEndpoint(spec, fallbackPort);
    }

    private void AddEndpoint(string host, int? port)
    {
        string normalized = host.Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(normalized)
            || ProcessOutboundEscapeMonitor.IsLoopbackHost(normalized))
        {
            return;
        }

        _allowedHosts.Add((normalized, port));

        if (IPAddress.TryParse(normalized, out IPAddress? directIp))
        {
            if (directIp.IsIPv4MappedToIPv6)
            {
                directIp = directIp.MapToIPv4();
            }

            if (!IPAddress.IsLoopback(directIp))
            {
                _allowedIps.Add((directIp, port));
            }

            return;
        }

        try
        {
            IPAddress[] resolved = Dns.GetHostAddresses(normalized);
            foreach (IPAddress ip in resolved)
            {
                IPAddress normIp = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                if (!IPAddress.IsLoopback(normIp))
                {
                    _allowedIps.Add((normIp, port));
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[AllowedHostConfiguredEndpoints] Could not resolve configured DB host '{Host}': {Message}",
                normalized,
                ex.Message);
        }
    }
}
