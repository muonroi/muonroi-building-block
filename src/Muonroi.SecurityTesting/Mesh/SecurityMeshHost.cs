using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Mesh;

/// <summary>
/// Captures a single cross-service HTTP hop routed in-process by <see cref="SecurityMeshHost"/>.
/// </summary>
/// <param name="SourceService">Logical name of the calling service.</param>
/// <param name="TargetService">Logical name of the destination service.</param>
/// <param name="Method">HTTP method executed.</param>
/// <param name="RequestUri">Outbound request URI sent by the calling service.</param>
/// <param name="HadAuthorizationHeader">Whether the outbound request carried an <c>Authorization</c> header.</param>
/// <param name="TenantHeaderValue">Value of the inspected tenant header (for example <c>X-Tenant-Id</c>), if present.</param>
/// <param name="StatusCode">HTTP status code returned by the downstream service, or <c>0</c> when the hop threw or timed out.</param>
/// <param name="GrpcStatus">Optional HTTP/2 <c>grpc-status</c> trailer or header value when the hop was a gRPC call.</param>
/// <param name="TimestampUtc">UTC timestamp when the cross-service hop completed.</param>
/// <param name="CorrelationId">Optional trace/correlation identifier carried on the request or response.</param>
/// <param name="IsVirtualized"><see langword="false"/> when served by a real in-process peer service; <see langword="true"/> when served by a synthetic stub.</param>
/// <param name="ExceptionSummary">Optional sanitized exception summary when the hop failed or timed out.</param>
/// <param name="ElapsedMs">Optional round-trip latency in milliseconds.</param>
/// <param name="PeerSqlReadCount">Number of SQL <c>SELECT</c> commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlWriteCount">Number of substantive (non-infrastructure) SQL write commands (<c>INSERT</c>/<c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c>/<c>REPLACE</c>) executed by the target peer service during this hop.</param>
/// <param name="PeerSqlWriteTables">Optional distinct ordered list of substantive table names mutated by the target peer service during this hop, or <see langword="null"/> when no substantive writes occurred.</param>
/// <param name="PeerSqlReferencedIds">Optional distinct sanitized entity identifier values (GUIDs or positive ID parameters, never secrets) referenced by non-infrastructure SQL commands executed by the target peer service during this hop, or <see langword="null"/> when SQL parameter capture was unavailable.</param>
/// <param name="PeerSqlInsertCount">Number of substantive (non-infrastructure) SQL <c>INSERT</c>/<c>REPLACE</c> commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlUpdateCount">Number of substantive (non-infrastructure) SQL <c>UPDATE</c> commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlDeleteCount">Number of substantive (non-infrastructure) SQL <c>DELETE</c>/<c>MERGE</c> commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlMutationReferencedIds">Optional distinct sanitized entity identifier values referenced specifically in substantive <c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c> statements (excluding <c>SELECT</c> reads and pure <c>INSERT</c> statements), or <see langword="null"/> when SQL capture was unavailable.</param>
/// <param name="PeerSqlInsertReferencedIds">Optional distinct sanitized entity identifier values referenced specifically in substantive <c>INSERT</c>/<c>REPLACE</c> statements, or <see langword="null"/> when SQL capture was unavailable.</param>
/// <param name="PeerSqlWriteEvents">Optional chronologically ordered substantive SQL write events (with global monotonic sequence numbers, UTC ticks, table names, operations, updated columns, and referenced IDs) executed by the target peer service during this hop.</param>
/// <param name="PeerSqlReadTables">Optional distinct ordered list of substantive table names read via SQL <c>SELECT</c> commands by the target peer service during this hop, or <see langword="null"/> when no substantive reads occurred.</param>
/// <param name="PeerSqlStatements">Optional chronologically ordered per-statement SQL evidence records executed by the target peer service during this hop (Aspect 1 / S2).</param>
/// <param name="SequenceNumber">Monotonic process-wide sequence number captured when this peer call started, strictly before any SQL executed inside the peer (Aspect 1).</param>
/// <param name="PeerSqlPassiveWriteCount">Number of pure <c>INSERT</c> commands classified as passive journaling under the Gate item 5 statement-and-model sink rule.</param>
/// <param name="PeerSqlPassiveReasons">Distinct auditable <see cref="WriteSinkPassiveReason"/> names recorded for passive peer writes (e.g. <c>NotInModel</c>, <c>WriteOnlySink</c>, <c>ConfiguredPassivePattern</c>), or <see langword="null"/> when none occurred.</param>
public sealed record MeshHttpCallRecord(
    string SourceService,
    string TargetService,
    string Method,
    string RequestUri,
    bool HadAuthorizationHeader,
    string? TenantHeaderValue,
    int StatusCode,
    string? GrpcStatus = null,
    DateTimeOffset TimestampUtc = default,
    string? CorrelationId = null,
    bool IsVirtualized = false,
    string? ExceptionSummary = null,
    long? ElapsedMs = null,
    int PeerSqlReadCount = 0,
    int PeerSqlWriteCount = 0,
    IReadOnlyList<string>? PeerSqlWriteTables = null,
    IReadOnlyList<string>? PeerSqlReferencedIds = null,
    int PeerSqlInsertCount = 0,
    int PeerSqlUpdateCount = 0,
    int PeerSqlDeleteCount = 0,
    IReadOnlyList<string>? PeerSqlMutationReferencedIds = null,
    IReadOnlyList<string>? PeerSqlInsertReferencedIds = null,
    IReadOnlyList<PeerSqlWriteEventRecord>? PeerSqlWriteEvents = null,
    IReadOnlyList<string>? PeerSqlReadTables = null,
    IReadOnlyList<SqlStatementEvidenceRecord>? PeerSqlStatements = null,
    long SequenceNumber = 0,
    int PeerSqlPassiveWriteCount = 0,
    IReadOnlyList<string>? PeerSqlPassiveReasons = null);

/// <summary>
/// Represents an integration or domain event envelope routed through <see cref="InMemoryMeshEventBridge"/>.
/// </summary>
/// <param name="EventId">Unique idempotency identifier of the event.</param>
/// <param name="EventType">Logical event type name (for example <c>OrderCreated</c>).</param>
/// <param name="SourceService">Logical name of the publishing service.</param>
/// <param name="TenantId">Ambient tenant identifier associated with the event, if any.</param>
/// <param name="PayloadJson">Serialized JSON event payload.</param>
public sealed record MeshEventEnvelope(
    string EventId,
    string EventType,
    string SourceService,
    string? TenantId,
    string PayloadJson);

/// <summary>
/// Deterministic in-memory cross-service event bridge that dispatches <see cref="MeshEventEnvelope"/> instances
/// to registered async consumers and supports duplicate delivery testing for consumer idempotency verification.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class InMemoryMeshEventBridge
{
    private readonly object _sync = new();
    private readonly Dictionary<string, List<Func<MeshEventEnvelope, CancellationToken, Task>>> _consumers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MeshEventEnvelope> _deliveredEvents = [];

    /// <summary>
    /// Gets a chronological snapshot of every event delivery executed through this bridge.
    /// </summary>
    public IReadOnlyList<MeshEventEnvelope> DeliveredEvents
    {
        get
        {
            lock (_sync)
            {
                return [.. _deliveredEvents];
            }
        }
    }

    /// <summary>
    /// Registers an asynchronous consumer callback for events matching <paramref name="eventType"/>.
    /// </summary>
    /// <param name="eventType">Logical event type name.</param>
    /// <param name="consumer">Async consumer delegate.</param>
    public void Subscribe(
        string eventType,
        Func<MeshEventEnvelope, CancellationToken, Task> consumer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(consumer);

        lock (_sync)
        {
            if (!_consumers.TryGetValue(eventType, out List<Func<MeshEventEnvelope, CancellationToken, Task>>? list))
            {
                list = [];
                _consumers[eventType] = list;
            }

            list.Add(consumer);
        }
    }

    /// <summary>
    /// Registers an asynchronous consumer callback (without cancellation token) for events matching <paramref name="eventType"/>.
    /// </summary>
    /// <param name="eventType">Logical event type name.</param>
    /// <param name="consumer">Async consumer delegate.</param>
    public void Subscribe(
        string eventType,
        Func<MeshEventEnvelope, Task> consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        Subscribe(eventType, (envelope, _) => consumer(envelope));
    }

    /// <summary>
    /// Publishes <paramref name="envelope"/> once to all consumers subscribed to <see cref="MeshEventEnvelope.EventType"/>.
    /// </summary>
    /// <param name="envelope">The event envelope to deliver.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task PublishAsync(
        MeshEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.EventType);

        List<Func<MeshEventEnvelope, CancellationToken, Task>> snapshot;
        lock (_sync)
        {
            _deliveredEvents.Add(envelope);
            snapshot = _consumers.TryGetValue(envelope.EventType, out List<Func<MeshEventEnvelope, CancellationToken, Task>>? list)
                ? [.. list]
                : [];
        }

        foreach (Func<MeshEventEnvelope, CancellationToken, Task> consumer in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await consumer(envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Delivers the identical <paramref name="envelope"/> (same <see cref="MeshEventEnvelope.EventId"/>) twice
    /// sequentially to test at-least-once consumer idempotency.
    /// </summary>
    /// <param name="envelope">The event envelope to deliver twice.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task PublishDuplicateAsync(
        MeshEventEnvelope envelope,
        CancellationToken cancellationToken = default)
        => PublishDuplicateAsync(envelope, onBetweenDeliveriesAsync: null, cancellationToken);

    /// <summary>
    /// Clears the recorded <see cref="DeliveredEvents"/> history without removing subscriptions.
    /// </summary>
    public void ClearDeliveredEvents()
    {
        lock (_sync)
        {
            _deliveredEvents.Clear();
        }
    }

    internal async Task PublishDuplicateAsync(
        MeshEventEnvelope envelope,
        Func<Task>? onBetweenDeliveriesAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        await PublishAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (onBetweenDeliveriesAsync is not null)
        {
            await onBetweenDeliveriesAsync().ConfigureAwait(false);
        }

        await PublishAsync(envelope, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <see cref="DelegatingHandler"/> injected into a mesh service's <see cref="IHttpClientFactory"/> pipeline
/// to forward matching outbound HTTP requests in-memory directly to a target service's <see cref="TestServer"/>
/// while recording every cross-service hop.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class MeshHttpRoutingHandler : DelegatingHandler
{
    private readonly string _sourceService;
    private readonly SecurityMeshHost _meshHost;

    internal MeshHttpRoutingHandler(string sourceService, SecurityMeshHost meshHost)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceService);
        ArgumentNullException.ThrowIfNull(meshHost);

        _sourceService = sourceService;
        _meshHost = meshHost;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RequestUri is not null
            && _meshHost.TryResolveHttpRoute(_sourceService, request.RequestUri, out string targetService))
        {
            return await _meshHost
                .ForwardHttpInMemoryAsync(_sourceService, targetService, request, cancellationToken)
                .ConfigureAwait(false);
        }

        if (InnerHandler is not null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            RequestMessage = request,
            ReasonPhrase = "Unrouted mesh request with no inner handler"
        };
    }
}

/// <summary>
/// Hosts multiple isolated ASP.NET Core microservices in-process (each with its own DI container and database),
/// routes cross-service <see cref="HttpClient"/> calls directly in RAM between <see cref="TestServer"/> instances,
/// bridges cross-service events in memory, and verifies tenant/auth propagation (<c>MSEC305</c>) and
/// duplicate-event idempotency (<c>MSEC306</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityMeshHost : IAsyncDisposable, IDisposable
{
    private sealed class PeerPipelineInsertShapeTracker
    {
        public readonly ConcurrentDictionary<string, byte> DistinctEndpoints = new(StringComparer.OrdinalIgnoreCase);
        private int _refusedBeforeHandlerFlag;

        public void MarkRefusedBeforeHandler() => Interlocked.Exchange(ref _refusedBeforeHandlerFlag, 1);

        public bool IsPerRequestPipelineWrite =>
            DistinctEndpoints.Count >= 3 && Volatile.Read(ref _refusedBeforeHandlerFlag) != 0;
    }

    private sealed record RecordedPeerInsertHop(
        int RecordIndex,
        string TargetService,
        IMeshServiceHost TargetHost,
        string CallerIdentityKey,
        IReadOnlyList<ObservedSqlCommand> Commands);

    private readonly object _sync = new();
    private readonly Dictionary<string, IMeshServiceHost> _services = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<MeshHttpRouteEntry>> _routesBySource = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _observedPeerSelectTablesByServiceAndCaller = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, PeerPipelineInsertShapeTracker>> _pipelinePeerInsertShapesByService = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MeshHttpCallRecord> _recordedCalls = [];
    private readonly List<RecordedPeerInsertHop> _recordedPeerInsertHops = [];
    private readonly AsyncLocal<string?> _activeTenantHeaderName = new();
    private readonly AsyncLocal<string?> _activeCorrelationId = new();
    private readonly ScopedEfSqlAuditListener _peerSqlListener;
    private readonly ILogger<SecurityMeshHost> _logger;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityMeshHost"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityMeshHost(ILogger<SecurityMeshHost>? logger = null)
    {
        _logger = logger ?? NullLogger<SecurityMeshHost>.Instance;
        _peerSqlListener = new ScopedEfSqlAuditListener();
    }

    /// <summary>
    /// Gets a chronological snapshot of all cross-service HTTP hops routed through this mesh.
    /// </summary>
    public IReadOnlyList<MeshHttpCallRecord> RecordedCrossServiceCalls
    {
        get
        {
            lock (_sync)
            {
                return [.. _recordedCalls];
            }
        }
    }

    /// <summary>
    /// Returns a chronological snapshot of recorded cross-service HTTP hops whose
    /// <see cref="MeshHttpCallRecord.CorrelationId"/> matches <paramref name="correlationId"/>
    /// (<see cref="StringComparison.OrdinalIgnoreCase"/>).
    /// </summary>
    /// <param name="correlationId">Correlation or trace identifier to filter by.</param>
    /// <returns>
    /// A snapshot list of matching <see cref="MeshHttpCallRecord"/> entries in chronological order,
    /// or an empty list when <paramref name="correlationId"/> is <see langword="null"/> or whitespace.
    /// </returns>
    public IReadOnlyList<MeshHttpCallRecord> GetCallsByCorrelationId(string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            return [];
        }

        string target = correlationId.Trim();
        lock (_sync)
        {
            List<MeshHttpCallRecord> matches = [];
            foreach (MeshHttpCallRecord record in _recordedCalls)
            {
                if (!string.IsNullOrWhiteSpace(record.CorrelationId)
                    && string.Equals(record.CorrelationId.Trim(), target, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(record);
                }
            }

            return matches;
        }
    }

    /// <summary>
    /// Gets a thread-safe snapshot mapping logical service names to their root <see cref="IServiceProvider"/>
    /// for all services that have been started/cached in this mesh, enabling gateway audits to inspect peer
    /// <c>DbContext</c> instances when verifying or discovering seeded entities.
    /// </summary>
    public IReadOnlyDictionary<string, IServiceProvider> PeerServiceProviders
    {
        get
        {
            Dictionary<string, IServiceProvider> snapshot = new(StringComparer.OrdinalIgnoreCase);
            lock (_sync)
            {
                foreach ((string name, IMeshServiceHost host) in _services)
                {
                    if (host.TryGetStartedServices() is { } startedServices)
                    {
                        snapshot[name] = startedServices;
                    }
                }
            }

            return snapshot;
        }
    }

    /// <summary>
    /// Gets the in-memory cross-service event bridge shared across services in this mesh.
    /// </summary>
    public InMemoryMeshEventBridge EventBridge { get; } = new();

    /// <summary>
    /// Adds an isolated in-process microservice backed by its own <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/>,
    /// DI container, and relational database.
    /// </summary>
    /// <typeparam name="TEntryPoint">ASP.NET Core entry point or startup type.</typeparam>
    /// <param name="serviceName">Unique logical service identifier (for example <c>orders</c> or <c>billing</c>).</param>
    /// <param name="configureOptions">Optional callback to customize <see cref="MuonroiSecurityTestOptions"/> for this service.</param>
    /// <param name="configureServices">Optional callback to register or override test services in this service's DI container.</param>
    /// <param name="seedPeerAsync">Optional asynchronous seeding hook invoked automatically before <see cref="RunDeepAuditAsync"/> runs.</param>
    /// <returns>This <see cref="SecurityMeshHost"/> instance for fluent chaining.</returns>
    public SecurityMeshHost AddService<TEntryPoint>(
        string serviceName,
        Action<MuonroiSecurityTestOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null,
        Func<IServiceProvider, CancellationToken, Task>? seedPeerAsync = null)
        where TEntryPoint : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        MuonroiSecurityTestOptions options = new();
        configureOptions?.Invoke(options);

        MeshHttpMessageHandlerBuilderFilter meshFilter = new(serviceName, this);
        MeshCorrelationStartupFilter correlationFilter = new(this);

        MuonroiSecurityWebAppFactory<TEntryPoint> factory = new(
            options,
            services =>
            {
                // Insert before SandboxHttpMessageHandlerBuilderFilter so matching mesh routes are handled in-memory
                // before non-mesh external calls fall through to virtual gRPC or the outbound sandbox interceptor.
                RegisterMeshFilterAtHead(services, meshFilter);
                services.AddSingleton<IStartupFilter>(correlationFilter);
                services.TryAddSingleton(EventBridge);
                services.TryAddSingleton(this);
                configureServices?.Invoke(services);
            });

        MeshServiceHost<TEntryPoint> host = new(serviceName, factory, seedPeerAsync, _logger);

        lock (_sync)
        {
            if (_services.ContainsKey(serviceName))
            {
                host.Dispose();
                throw new InvalidOperationException($"Service '{serviceName}' is already registered in SecurityMeshHost.");
            }

            _services[serviceName] = host;
        }

        return this;
    }

    /// <summary>
    /// Configures in-memory HTTP routing so outbound calls from <paramref name="sourceService"/> matching
    /// <paramref name="targetBaseUri"/> are dispatched directly to <paramref name="targetService"/>'s in-process <see cref="TestServer"/>.
    /// </summary>
    /// <param name="sourceService">Logical name of the calling service.</param>
    /// <param name="targetBaseUri">Base URI prefix (for example <c>https://billing.internal</c>).</param>
    /// <param name="targetService">Logical name of the target service.</param>
    /// <returns>This <see cref="SecurityMeshHost"/> instance for fluent chaining.</returns>
    public SecurityMeshHost RouteHttp(
        string sourceService,
        string targetBaseUri,
        string targetService)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceService);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetService);

        if (!Uri.TryCreate(targetBaseUri.Trim(), UriKind.Absolute, out Uri? parsedBaseUri))
        {
            throw new ArgumentException(
                $"Target base URI '{targetBaseUri}' must be a valid absolute URI.",
                nameof(targetBaseUri));
        }

        string normalizedPrefix = parsedBaseUri.AbsoluteUri.TrimEnd('/');

        lock (_sync)
        {
            if (!_routesBySource.TryGetValue(sourceService, out List<MeshHttpRouteEntry>? routes))
            {
                routes = [];
                _routesBySource[sourceService] = routes;
            }

            routes.RemoveAll(r => string.Equals(r.NormalizedBaseUri, normalizedPrefix, StringComparison.OrdinalIgnoreCase));
            routes.Add(new MeshHttpRouteEntry(normalizedPrefix, targetService));
        }

        return this;
    }

    /// <summary>
    /// Configures in-memory HTTP/2 gRPC routing so outbound <c>Grpc.Net.Client</c> (<c>application/grpc</c>) calls
    /// from <paramref name="sourceService"/> matching <paramref name="targetBaseUri"/> are dispatched directly to
    /// <paramref name="targetService"/>'s in-process <see cref="TestServer"/> preserving HTTP/2 version and gRPC trailers.
    /// </summary>
    /// <param name="sourceService">Logical name of the calling BFF/service.</param>
    /// <param name="targetBaseUri">gRPC downstream base URI prefix (for example <c>http://127.0.0.1:5101</c>).</param>
    /// <param name="targetService">Logical name of the target gRPC service registered in this mesh.</param>
    /// <returns>This <see cref="SecurityMeshHost"/> instance for fluent chaining.</returns>
    public SecurityMeshHost RouteGrpc(
        string sourceService,
        string targetBaseUri,
        string targetService)
        => RouteHttp(sourceService, targetBaseUri, targetService);

    /// <summary>
    /// Creates an in-process <see cref="HttpClient"/> bound to <paramref name="serviceName"/>.
    /// </summary>
    /// <param name="serviceName">Logical name of the registered service.</param>
    /// <returns>An in-process <see cref="HttpClient"/> targeting the specified service.</returns>
    public HttpClient CreateClient(string serviceName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        IMeshServiceHost host = GetServiceHost(serviceName);
        return host.CreateClient();
    }

    /// <summary>
    /// Gets the root <see cref="IServiceProvider"/> of the in-process microservice registered under <paramref name="serviceName"/>
    /// (for example to seed peer data or inspect peer database state).
    /// </summary>
    /// <param name="serviceName">Logical name of the registered service.</param>
    /// <returns>The service's root <see cref="IServiceProvider"/>.</returns>
    public IServiceProvider GetServiceProvider(string serviceName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        IMeshServiceHost host = GetServiceHost(serviceName);
        return host.Services;
    }

    /// <summary>
    /// Seeds state or database records inside the in-process microservice registered under <paramref name="serviceName"/>
    /// by lazily starting its host, resolving its root <see cref="IServiceProvider"/>, and invoking <paramref name="seeder"/>.
    /// </summary>
    /// <param name="serviceName">Logical name of the registered service.</param>
    /// <param name="seeder">Asynchronous seeding delegate receiving the service's root <see cref="IServiceProvider"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SeedServiceAsync(
        string serviceName,
        Func<IServiceProvider, CancellationToken, Task> seeder,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(seeder);

        IServiceProvider serviceProvider = GetServiceProvider(serviceName);
        try
        {
            await seeder(serviceProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[SecurityMeshHost] SeedServiceAsync failed for service '{ServiceName}': {Message}",
                serviceName,
                ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Creates an <see cref="IServiceCollection"/> configurator that registers in-memory mesh HTTP and HTTP/2 gRPC
    /// routing for outbound calls originating from <paramref name="sourceService"/>, enabling standalone
    /// <see cref="AspNetSecurityAudit.RunDeepSimulationAsync{TEntryPoint}"/> runs to call real peer services hosted
    /// in this <see cref="SecurityMeshHost"/>.
    /// </summary>
    /// <param name="sourceService">Logical source service name matching <see cref="RouteHttp"/> / <see cref="RouteGrpc"/> rules.</param>
    /// <returns>A service-collection configurator callback suitable for <c>configureTestServices</c>.</returns>
    public Action<IServiceCollection> CreateRoutingServicesConfigurator(string sourceService)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceService);

        MeshHttpMessageHandlerBuilderFilter meshFilter = new(sourceService, this);
        MeshCorrelationStartupFilter correlationFilter = new(this);
        return services =>
        {
            ArgumentNullException.ThrowIfNull(services);
            RegisterMeshFilterAtHead(services, meshFilter);
            services.AddSingleton<IStartupFilter>(correlationFilter);
            services.TryAddSingleton(EventBridge);
            services.TryAddSingleton(this);
        };
    }

    /// <summary>
    /// Runs a full <see cref="SecurityAuditOrchestrator"/> deep security audit directly against the already-hosted
    /// <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> of <paramref name="serviceName"/> inside this mesh,
    /// routing matched HTTP/gRPC endpoints to real in-process peer services while unrouted external gRPC endpoints
    /// continue to be virtualized by <see cref="VirtualGrpcDownstreamHandler"/>.
    /// </summary>
    /// <param name="serviceName">Logical name of the registered service to audit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The consolidated <see cref="MSecurityAuditReport"/>.</returns>
    public async Task<MSecurityAuditReport> RunDeepAuditAsync(
        string serviceName,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        IMeshServiceHost host = GetServiceHost(serviceName);

        List<(string Name, IMeshServiceHost Host)> orderedHosts;
        lock (_sync)
        {
            orderedHosts = _services
                .OrderBy(kv => string.Equals(kv.Key, serviceName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .Select(static kv => (kv.Key, kv.Value))
                .ToList();
        }

        foreach ((string peerName, IMeshServiceHost peerHost) in orderedHosts)
        {
            if (!string.Equals(peerName, serviceName, StringComparison.OrdinalIgnoreCase))
            {
                await peerHost.EnsureWarmedUpAsync(cancellationToken).ConfigureAwait(false);
            }

            await peerHost.EnsureSeededAsync(peerName, cancellationToken).ConfigureAwait(false);
        }

        int startIndex;
        lock (_sync)
        {
            startIndex = _recordedCalls.Count;
        }

        MSecurityAuditReport report = await host.RunDeepAuditAsync(cancellationToken).ConfigureAwait(false);

        List<MeshHttpCallRecord> auditHops;
        lock (_sync)
        {
            auditHops = _recordedCalls.Skip(startIndex).ToList();
        }

        List<SecurityMeshCallTelemetry> telemetry = auditHops
            .Select(static hop => new SecurityMeshCallTelemetry(
                hop.SourceService,
                hop.TargetService,
                hop.Method,
                hop.RequestUri,
                hop.StatusCode,
                hop.GrpcStatus,
                hop.TimestampUtc,
                hop.CorrelationId,
                hop.IsVirtualized,
                hop.ExceptionSummary,
                hop.ElapsedMs,
                hop.PeerSqlReadCount,
                hop.PeerSqlWriteCount,
                hop.PeerSqlWriteTables,
                hop.PeerSqlReferencedIds))
            .ToList();

        report.MeshCrossServiceCalls = report.MeshCrossServiceCalls.Count > 0
            ? [.. report.MeshCrossServiceCalls, .. telemetry]
            : telemetry;

        return report;
    }

    /// <summary>
    /// Clears all recorded <see cref="RecordedCrossServiceCalls"/> entries.
    /// </summary>
    public void ClearRecordedCalls()
    {
        lock (_sync)
        {
            _recordedCalls.Clear();
            _recordedPeerInsertHops.Clear();
        }
    }

    /// <summary>
    /// Sends an authenticated tenant-scoped request to <paramref name="entryService"/> and inspects every resulting
    /// downstream cross-service HTTP hop. Emits a <see cref="MSecuritySeverity.Critical"/> <c>MSEC305</c> Confused Deputy
    /// finding if any hop drops <paramref name="tenantHeaderName"/>, transmits a different tenant identifier than
    /// <paramref name="expectedTenantId"/>, or strips an expected <c>Authorization</c> header.
    /// </summary>
    /// <param name="entryService">Logical name of the entry microservice.</param>
    /// <param name="method">HTTP method for the entry request.</param>
    /// <param name="relativeUri">Relative request URI on <paramref name="entryService"/>.</param>
    /// <param name="expectedTenantId">Expected tenant identifier that must be preserved across all downstream hops.</param>
    /// <param name="bearerToken">Optional bearer token attached to the entry request and verified for propagation.</param>
    /// <param name="jsonBody">Optional JSON request payload.</param>
    /// <param name="tenantHeaderName">Tenant header name to attach and verify (defaults to <c>X-Tenant-Id</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC305</c> findings discovered, or an empty list when all hops preserve context cleanly.</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyTenantAndAuthPropagationAsync(
        string entryService,
        HttpMethod method,
        string relativeUri,
        string expectedTenantId,
        string? bearerToken = null,
        string? jsonBody = null,
        string tenantHeaderName = "X-Tenant-Id",
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryService);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantHeaderName);

        int startIndex;
        lock (_sync)
        {
            startIndex = _recordedCalls.Count;
        }

        string? previousTenantHeader = _activeTenantHeaderName.Value;
        _activeTenantHeaderName.Value = tenantHeaderName;

        int entryStatusCode;
        try
        {
            using HttpClient client = CreateClient(entryService);
            using HttpRequestMessage request = new(method, relativeUri);
            request.Headers.TryAddWithoutValidation(tenantHeaderName, expectedTenantId);

            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                string rawToken = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? bearerToken["Bearer ".Length..].Trim()
                    : bearerToken.Trim();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
            }

            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using HttpResponseMessage response = await client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            entryStatusCode = (int)response.StatusCode;
        }
        finally
        {
            _activeTenantHeaderName.Value = previousTenantHeader;
        }

        List<MeshHttpCallRecord> hops;
        lock (_sync)
        {
            hops = _recordedCalls.Skip(startIndex).ToList();
        }

        List<MSecurityFinding> findings = [];
        string endpointId = $"{method.Method} {relativeUri}";
        bool expectAuthHeader = !string.IsNullOrWhiteSpace(bearerToken);

        foreach (MeshHttpCallRecord hop in hops)
        {
            if (string.IsNullOrWhiteSpace(hop.TenantHeaderValue))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC305,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-441",
                    EndpointId = endpointId,
                    LocationType = hop.SourceService,
                    LocationMember = $"->{hop.TargetService}",
                    Message =
                        $"{endpointId}: Cross-service hop '{hop.SourceService}' -> '{hop.TargetService}' ({hop.Method} {hop.RequestUri}) dropped required tenant header '{tenantHeaderName}' (expected '{expectedTenantId}'), creating a Confused Deputy tenant-isolation vulnerability.",
                    Evidence =
                        $"Hop={hop.SourceService}->{hop.TargetService}; Uri={hop.RequestUri}; Header={tenantHeaderName}; ExpectedTenant={expectedTenantId}; ActualTenant=<missing>; HadAuthorization={hop.HadAuthorizationHeader}; DownstreamStatus={hop.StatusCode}; EntryStatus={entryStatusCode}",
                    IsRuntimeFinding = true
                });
            }
            else if (!string.Equals(hop.TenantHeaderValue, expectedTenantId, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC305,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-441",
                    EndpointId = endpointId,
                    LocationType = hop.SourceService,
                    LocationMember = $"->{hop.TargetService}",
                    Message =
                        $"{endpointId}: Cross-service hop '{hop.SourceService}' -> '{hop.TargetService}' ({hop.Method} {hop.RequestUri}) transmitted mismatched tenant '{hop.TenantHeaderValue}' instead of expected '{expectedTenantId}' via '{tenantHeaderName}' (Confused Deputy).",
                    Evidence =
                        $"Hop={hop.SourceService}->{hop.TargetService}; Uri={hop.RequestUri}; Header={tenantHeaderName}; ExpectedTenant={expectedTenantId}; ActualTenant={hop.TenantHeaderValue}; HadAuthorization={hop.HadAuthorizationHeader}; DownstreamStatus={hop.StatusCode}; EntryStatus={entryStatusCode}",
                    IsRuntimeFinding = true
                });
            }

            if (expectAuthHeader && !hop.HadAuthorizationHeader)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC305,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-441",
                    EndpointId = endpointId,
                    LocationType = hop.SourceService,
                    LocationMember = $"->{hop.TargetService}",
                    Message =
                        $"{endpointId}: Cross-service hop '{hop.SourceService}' -> '{hop.TargetService}' ({hop.Method} {hop.RequestUri}) stripped the caller's Authorization header across the service boundary (Confused Deputy).",
                    Evidence =
                        $"Hop={hop.SourceService}->{hop.TargetService}; Uri={hop.RequestUri}; ExpectedTenant={expectedTenantId}; ActualTenant={hop.TenantHeaderValue ?? "<missing>"}; HadAuthorization=False; DownstreamStatus={hop.StatusCode}; EntryStatus={entryStatusCode}",
                    IsRuntimeFinding = true
                });
            }
        }

        _logger.LogInformation(
            "[SecurityMeshHost] Verified tenant/auth propagation for {EntryService} {EndpointId}: {HopCount} hop(s), {FindingCount} finding(s).",
            entryService,
            endpointId,
            hops.Count,
            findings.Count);

        return findings;
    }

    /// <summary>
    /// Delivers <paramref name="envelope"/> twice with the identical <see cref="MeshEventEnvelope.EventId"/> via
    /// <see cref="EventBridge"/> and verifies that the consumer does not produce additional side effects on duplicate delivery.
    /// Emits a <see cref="MSecuritySeverity.High"/> <c>MSEC306</c> finding when the side-effect count increases after the second delivery.
    /// </summary>
    /// <param name="envelope">The event envelope to deliver twice.</param>
    /// <param name="readSideEffectCountAsync">Delegate returning the current number of persisted side effects.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of <c>MSEC306</c> findings discovered, or an empty list when the consumer is idempotent.</returns>
    public async Task<IReadOnlyList<MSecurityFinding>> VerifyEventIdempotencyAsync(
        MeshEventEnvelope envelope,
        Func<Task<int>> readSideEffectCountAsync,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(readSideEffectCountAsync);

        int countBefore = await readSideEffectCountAsync().ConfigureAwait(false);
        int countAfterFirst = countBefore;

        await EventBridge
            .PublishDuplicateAsync(
                envelope,
                async () => countAfterFirst = await readSideEffectCountAsync().ConfigureAwait(false),
                cancellationToken)
            .ConfigureAwait(false);

        int countAfterSecond = await readSideEffectCountAsync().ConfigureAwait(false);

        if (countAfterSecond > countAfterFirst)
        {
            MSecurityFinding finding = new()
            {
                RuleId = MSecurityRuleIds.MSEC306,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API4:2023",
                OwaspTop10Category = "A04:2025",
                CweId = "CWE-841",
                EndpointId = $"EVENT {envelope.EventType}",
                LocationType = envelope.SourceService,
                LocationMember = envelope.EventType,
                Message =
                    $"Event '{envelope.EventType}' (EventId='{envelope.EventId}') produced duplicate side effects on at-least-once redelivery (count increased from {countAfterFirst} to {countAfterSecond}). Consumers must deduplicate by EventId.",
                Evidence =
                    $"EventId={envelope.EventId}; EventType={envelope.EventType}; SourceService={envelope.SourceService}; CountBefore={countBefore}; CountAfterFirst={countAfterFirst}; CountAfterSecond={countAfterSecond}",
                IsRuntimeFinding = true
            };

            return [finding];
        }

        return [];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<IMeshServiceHost> hosts;
        lock (_sync)
        {
            hosts = [.. _services.Values];
            _services.Clear();
            _routesBySource.Clear();
        }

        try
        {
            foreach (IMeshServiceHost host in hosts)
            {
                host.Dispose();
            }
        }
        finally
        {
            _peerSqlListener.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<IMeshServiceHost> hosts;
        lock (_sync)
        {
            hosts = [.. _services.Values];
            _services.Clear();
            _routesBySource.Clear();
        }

        try
        {
            foreach (IMeshServiceHost host in hosts)
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _peerSqlListener.Dispose();
        }
    }

    internal bool TryResolveHttpRoute(string sourceService, Uri requestUri, out string targetService)
    {
        string candidate = requestUri.AbsoluteUri;
        string? bestTarget = null;
        int bestLength = -1;

        lock (_sync)
        {
            if (_routesBySource.TryGetValue(sourceService, out List<MeshHttpRouteEntry>? routes))
            {
                foreach (MeshHttpRouteEntry route in routes)
                {
                    if (MatchesPrefix(candidate, route.NormalizedBaseUri)
                        && route.NormalizedBaseUri.Length > bestLength)
                    {
                        bestLength = route.NormalizedBaseUri.Length;
                        bestTarget = route.TargetService;
                    }
                }
            }
        }

        if (bestTarget is not null)
        {
            targetService = bestTarget;
            return true;
        }

        targetService = string.Empty;
        return false;
    }

    internal async Task<HttpResponseMessage> ForwardHttpInMemoryAsync(
        string sourceService,
        string targetService,
        HttpRequestMessage outboundRequest,
        CancellationToken cancellationToken)
    {
        IMeshServiceHost targetHost = GetServiceHost(targetService);
        string tenantHeaderName = _activeTenantHeaderName.Value ?? "X-Tenant-Id";

        Uri originalUri = outboundRequest.RequestUri ?? new Uri("http://localhost/");
        Uri targetUri = new(targetHost.BaseAddress, originalUri.PathAndQuery);
        string sanitizedUri = SanitizeRequestUri(originalUri);

        bool hadAuthorization = outboundRequest.Headers.Authorization is not null
            || outboundRequest.Headers.Contains("Authorization");
        string? tenantHeaderValue = TryExtractHeaderValue(outboundRequest, tenantHeaderName);
        string callerIdentityKey = BuildPeerCallerIdentityKey(outboundRequest, tenantHeaderValue, hadAuthorization);
        string peerEndpointKey = NormalizePeerEndpointKey(outboundRequest.Method.Method, originalUri.AbsolutePath);

        string correlationId = TryExtractHeaderValue(outboundRequest, "X-Correlation-Id")
            ?? TryExtractHeaderValue(outboundRequest, "traceparent")
            ?? TryExtractHeaderValue(outboundRequest, "X-Request-Id")
            ?? _activeCorrelationId.Value
            ?? Activity.Current?.Id
            ?? Guid.NewGuid().ToString("N");

        using HttpRequestMessage forwardedRequest = await CloneRequestAsync(
                outboundRequest,
                targetUri,
                cancellationToken)
            .ConfigureAwait(false);

        if (!forwardedRequest.Headers.Contains("X-Correlation-Id"))
        {
            forwardedRequest.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);
        }

        IReadOnlyList<ObservedSqlCommand> capturedPeerSql = [];
        long callSequenceNumber = SqlStatementSqlParser.NextSequenceNumber();
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using HttpClient targetClient = targetHost.CreateClient();
            using HttpResponseMessage targetResponse = await SendInIsolatedExecutionContextAsync(
                    targetClient,
                    forwardedRequest,
                    sqlCommands => capturedPeerSql = sqlCommands,
                    cancellationToken)
                .ConfigureAwait(false);

            HttpResponseMessage bufferedResponse = await CloneResponseAsync(
                    targetResponse,
                    outboundRequest,
                    cancellationToken)
                .ConfigureAwait(false);

            sw.Stop();
            string? grpcStatus = TryExtractResponseHeaderValue(bufferedResponse, "grpc-status");
            int responseStatusCode = (int)bufferedResponse.StatusCode;
            bool newlyPromotedPipelineShape = RecordPeerPipelineAndReadObservations(
                targetService,
                peerEndpointKey,
                callerIdentityKey,
                hadAuthorization,
                responseStatusCode,
                grpcStatus,
                capturedPeerSql);
            ScopedSqlCommandSummary peerSqlSummary = SummarizePeerSqlCommands(
                targetService,
                targetHost,
                callerIdentityKey,
                capturedPeerSql);

            string effectiveCorrelationId = TryExtractHeaderValue(outboundRequest, "X-Correlation-Id")
                ?? TryExtractHeaderValue(outboundRequest, "traceparent")
                ?? TryExtractHeaderValue(outboundRequest, "X-Request-Id")
                ?? TryExtractResponseHeaderValue(bufferedResponse, "X-Correlation-Id")
                ?? TryExtractResponseHeaderValue(bufferedResponse, "X-Request-Id")
                ?? correlationId;

            IReadOnlyList<string>? peerSqlPassiveReasons = peerSqlSummary.PassiveWriteReasons is { Count: > 0 }
                ? peerSqlSummary.PassiveWriteReasons.Select(static r => r.ToString()).ToList()
                : null;

            MeshHttpCallRecord record = new(
                sourceService,
                targetService,
                outboundRequest.Method.Method,
                sanitizedUri,
                hadAuthorization,
                tenantHeaderValue,
                responseStatusCode,
                grpcStatus,
                DateTimeOffset.UtcNow,
                effectiveCorrelationId,
                IsVirtualized: false,
                ExceptionSummary: null,
                ElapsedMs: sw.ElapsedMilliseconds,
                PeerSqlReadCount: peerSqlSummary.ReadCount,
                PeerSqlWriteCount: peerSqlSummary.WriteCount,
                PeerSqlWriteTables: peerSqlSummary.WriteTables,
                PeerSqlReferencedIds: peerSqlSummary.ReferencedIds,
                PeerSqlInsertCount: peerSqlSummary.InsertCount,
                PeerSqlUpdateCount: peerSqlSummary.UpdateCount,
                PeerSqlDeleteCount: peerSqlSummary.DeleteCount,
                PeerSqlMutationReferencedIds: peerSqlSummary.MutationReferencedIds,
                PeerSqlInsertReferencedIds: peerSqlSummary.InsertReferencedIds,
                PeerSqlWriteEvents: peerSqlSummary.WriteEvents,
                PeerSqlReadTables: peerSqlSummary.ReadTables,
                PeerSqlStatements: peerSqlSummary.Statements,
                SequenceNumber: callSequenceNumber,
                PeerSqlPassiveWriteCount: peerSqlSummary.PassiveWriteCount,
                PeerSqlPassiveReasons: peerSqlPassiveReasons);

            lock (_sync)
            {
                int recordIdx = _recordedCalls.Count;
                _recordedCalls.Add(record);
                if (peerSqlSummary.InsertCount > 0 || peerSqlSummary.PassiveWriteCount > 0)
                {
                    _recordedPeerInsertHops.Add(new RecordedPeerInsertHop(
                        recordIdx,
                        targetService,
                        targetHost,
                        callerIdentityKey,
                        capturedPeerSql));
                }

                if (newlyPromotedPipelineShape)
                {
                    ReconcileEarlierPeerInsertHopsLocked(targetService);
                }
            }

            return bufferedResponse;
        }
        catch (Exception ex)
        {
            sw.Stop();
            bool newlyPromotedPipelineShape = RecordPeerPipelineAndReadObservations(
                targetService,
                peerEndpointKey,
                callerIdentityKey,
                hadAuthorization,
                responseStatusCode: 0,
                grpcStatus: null,
                capturedPeerSql);
            ScopedSqlCommandSummary peerSqlSummary = SummarizePeerSqlCommands(
                targetService,
                targetHost,
                callerIdentityKey,
                capturedPeerSql);

            string exceptionSummary = $"{ex.GetType().Name}: {Truncate(ex.Message, 200)}";
            _logger.LogWarning(
                ex,
                "[SecurityMeshHost] Cross-service hop '{SourceService}' -> '{TargetService}' ({Method} {RequestUri}, CorrelationId={CorrelationId}) failed after {ElapsedMs}ms: {ExceptionSummary}",
                sourceService,
                targetService,
                outboundRequest.Method.Method,
                sanitizedUri,
                correlationId,
                sw.ElapsedMilliseconds,
                exceptionSummary);

            IReadOnlyList<string>? peerSqlPassiveReasons = peerSqlSummary.PassiveWriteReasons is { Count: > 0 }
                ? peerSqlSummary.PassiveWriteReasons.Select(static r => r.ToString()).ToList()
                : null;

            MeshHttpCallRecord failureRecord = new(
                sourceService,
                targetService,
                outboundRequest.Method.Method,
                sanitizedUri,
                hadAuthorization,
                tenantHeaderValue,
                StatusCode: 0,
                GrpcStatus: null,
                TimestampUtc: DateTimeOffset.UtcNow,
                CorrelationId: correlationId,
                IsVirtualized: false,
                ExceptionSummary: exceptionSummary,
                ElapsedMs: sw.ElapsedMilliseconds,
                PeerSqlReadCount: peerSqlSummary.ReadCount,
                PeerSqlWriteCount: peerSqlSummary.WriteCount,
                PeerSqlWriteTables: peerSqlSummary.WriteTables,
                PeerSqlReferencedIds: peerSqlSummary.ReferencedIds,
                PeerSqlInsertCount: peerSqlSummary.InsertCount,
                PeerSqlUpdateCount: peerSqlSummary.UpdateCount,
                PeerSqlDeleteCount: peerSqlSummary.DeleteCount,
                PeerSqlMutationReferencedIds: peerSqlSummary.MutationReferencedIds,
                PeerSqlInsertReferencedIds: peerSqlSummary.InsertReferencedIds,
                PeerSqlWriteEvents: peerSqlSummary.WriteEvents,
                PeerSqlReadTables: peerSqlSummary.ReadTables,
                PeerSqlStatements: peerSqlSummary.Statements,
                SequenceNumber: callSequenceNumber,
                PeerSqlPassiveWriteCount: peerSqlSummary.PassiveWriteCount,
                PeerSqlPassiveReasons: peerSqlPassiveReasons);

            lock (_sync)
            {
                int recordIdx = _recordedCalls.Count;
                _recordedCalls.Add(failureRecord);
                if (peerSqlSummary.InsertCount > 0 || peerSqlSummary.PassiveWriteCount > 0)
                {
                    _recordedPeerInsertHops.Add(new RecordedPeerInsertHop(
                        recordIdx,
                        targetService,
                        targetHost,
                        callerIdentityKey,
                        capturedPeerSql));
                }

                if (newlyPromotedPipelineShape)
                {
                    ReconcileEarlierPeerInsertHopsLocked(targetService);
                }
            }

            throw;
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string normalized = value.ReplaceLineEndings(" ").Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        return maxLength > 3
            ? string.Concat(normalized.AsSpan(0, maxLength - 3), "...")
            : normalized[..maxLength];
    }

    internal static string SanitizeRequestUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        string query = uri.Query;
        if (string.IsNullOrEmpty(query))
        {
            return uri.ToString();
        }

        string trimmedQuery = query.TrimStart('?');
        if (string.IsNullOrEmpty(trimmedQuery))
        {
            return uri.GetLeftPart(UriPartial.Path);
        }

        string[] pairs = trimmedQuery.Split('&', StringSplitOptions.RemoveEmptyEntries);
        List<string> sanitizedPairs = new(pairs.Length);
        foreach (string pair in pairs)
        {
            int eqIndex = pair.IndexOf('=');
            if (eqIndex < 0)
            {
                sanitizedPairs.Add(IsSensitiveQueryToken(pair) ? "[REDACTED]" : pair);
                continue;
            }

            string key = pair[..eqIndex];
            string value = pair[(eqIndex + 1)..];
            if (IsSensitiveQueryToken(key) || IsSensitiveQueryToken(value))
            {
                sanitizedPairs.Add($"{key}=[REDACTED]");
            }
            else
            {
                sanitizedPairs.Add(pair);
            }
        }

        string basePart = uri.GetLeftPart(UriPartial.Path);
        return sanitizedPairs.Count > 0
            ? $"{basePart}?{string.Join('&', sanitizedPairs)}"
            : basePart;
    }

    private static bool IsSensitiveQueryToken(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        return segment.Contains("token", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("key", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("password", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("pwd", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractResponseHeaderValue(HttpResponseMessage response, string headerName)
    {
        if (response.TrailingHeaders.TryGetValues(headerName, out IEnumerable<string>? trailingValues))
        {
            string joined = string.Join(",", trailingValues);
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        if (response.Headers.TryGetValues(headerName, out IEnumerable<string>? headerValues))
        {
            string joined = string.Join(",", headerValues);
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        return null;
    }

    private Task<HttpResponseMessage> SendInIsolatedExecutionContextAsync(
        HttpClient targetClient,
        HttpRequestMessage forwardedRequest,
        Action<IReadOnlyList<ObservedSqlCommand>> onSqlCaptured,
        CancellationToken cancellationToken)
    {
        // Isolate the in-process peer TestServer hop from the caller's ExecutionContext so static
        // AsyncLocal<T> state (especially ASP.NET Core's HttpContextAccessor.HttpContextHolder, whose
        // mutable Context reference is nulled when the peer TestServer disposes its request, as well as
        // AsyncLocal tenant/work-context accessors) cannot leak into or clobber the caller's request.
        // Opening BeginCapture inside the isolated task ensures its AsyncLocal flows strictly into
        // this peer TestServer's EF Core / SqlClient pipeline and captures only this hop's SQL commands.
        Task<HttpResponseMessage> peerTask;
        using (ExecutionContext.SuppressFlow())
        {
            peerTask = Task.Run(
                async () =>
                {
                    using IDisposable sqlCapture = _peerSqlListener.BeginCapture(out List<ObservedSqlCommand> peerSqlCommands);
                    try
                    {
                        return await targetClient
                            .SendAsync(forwardedRequest, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        List<ObservedSqlCommand> snapshot;
                        lock (peerSqlCommands)
                        {
                            snapshot = [.. peerSqlCommands];
                        }

                        onSqlCaptured(snapshot);
                    }
                },
                cancellationToken);
        }

        return peerTask;
    }

    private bool RecordPeerPipelineAndReadObservations(
        string targetService,
        string peerEndpointKey,
        string callerIdentityKey,
        bool hadAuthorization,
        int responseStatusCode,
        string? grpcStatus,
        IReadOnlyList<ObservedSqlCommand> commands)
    {
        if (commands.Count == 0)
        {
            return false;
        }

        // Collect all SELECT tables executed during this hop.
        HashSet<string> hopSelectedTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (!string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddNormalizedTable(hopSelectedTables, cmd.TableName);
            if (cmd.Statement is not null)
            {
                foreach (string referenced in cmd.Statement.TablesReferenced)
                {
                    AddNormalizedTable(hopSelectedTables, referenced);
                }
            }

            if (!string.IsNullOrWhiteSpace(cmd.CommandText))
            {
                foreach (string extraReadTable in ScopedEfSqlAuditListener.ExtractSelectReadTables(cmd.CommandText))
                {
                    AddNormalizedTable(hopSelectedTables, extraReadTable);
                }
            }
        }

        // Corrected Rule 2: Record read-back tables strictly under this probing caller identity,
        // and only when the peer hop succeeded (HTTP 2xx and gRPC OK/none).
        bool hopSucceeded = responseStatusCode is >= 200 and < 300
            && (string.IsNullOrWhiteSpace(grpcStatus) || string.Equals(grpcStatus.Trim(), "0", StringComparison.Ordinal));
        if (hopSucceeded && hopSelectedTables.Count > 0)
        {
            string callerScopeKey = $"{targetService}|{callerIdentityKey}";
            ConcurrentDictionary<string, byte> callerObservedReads =
                _observedPeerSelectTablesByServiceAndCaller.GetOrAdd(
                    callerScopeKey,
                    static _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
            foreach (string table in hopSelectedTables)
            {
                callerObservedReads.TryAdd(table, 0);
            }
        }

        // Corrected Rule 1: Record pure INSERT statement shapes per peer service to detect
        // per-request middleware writes (>= 3 distinct endpoints + >= 1 pre-handler refusal).
        ConcurrentDictionary<string, PeerPipelineInsertShapeTracker> serviceShapes =
            _pipelinePeerInsertShapesByService.GetOrAdd(
                targetService,
                static _ => new ConcurrentDictionary<string, PeerPipelineInsertShapeTracker>(StringComparer.OrdinalIgnoreCase));

        bool newlyPromoted = false;
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (!string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                || WriteSinkClassifier.IsExistingRowUpsertSql(cmd.CommandText))
            {
                continue;
            }

            if (!WriteSinkClassifier.TryExtractInsertStatementShape(cmd.CommandText, cmd.TableName, out string shapeKey))
            {
                continue;
            }

            PeerPipelineInsertShapeTracker tracker = serviceShapes.GetOrAdd(
                shapeKey,
                static _ => new PeerPipelineInsertShapeTracker());
            bool wasPipeline = tracker.IsPerRequestPipelineWrite;
            tracker.DistinctEndpoints.TryAdd(peerEndpointKey, 0);
            if (IsPeerRequestRefusedBeforeHandler(responseStatusCode, grpcStatus, hadAuthorization, hopSelectedTables, cmd.TableName))
            {
                tracker.MarkRefusedBeforeHandler();
            }

            if (!wasPipeline && tracker.IsPerRequestPipelineWrite)
            {
                newlyPromoted = true;
            }
        }

        return newlyPromoted;
    }

    private void ReconcileEarlierPeerInsertHopsLocked(string targetService)
    {
        for (int i = 0; i < _recordedPeerInsertHops.Count; i++)
        {
            RecordedPeerInsertHop hop = _recordedPeerInsertHops[i];
            if (!string.Equals(hop.TargetService, targetService, StringComparison.OrdinalIgnoreCase)
                || hop.RecordIndex < 0
                || hop.RecordIndex >= _recordedCalls.Count)
            {
                continue;
            }

            ScopedSqlCommandSummary updatedSummary = SummarizePeerSqlCommands(
                hop.TargetService,
                hop.TargetHost,
                hop.CallerIdentityKey,
                hop.Commands);
            MeshHttpCallRecord existing = _recordedCalls[hop.RecordIndex];
            IReadOnlyList<string>? updatedPassiveReasons = updatedSummary.PassiveWriteReasons is { Count: > 0 }
                ? updatedSummary.PassiveWriteReasons.Select(static r => r.ToString()).ToList()
                : null;
            bool reasonsChanged = !(existing.PeerSqlPassiveReasons ?? []).SequenceEqual(
                updatedPassiveReasons ?? [],
                StringComparer.Ordinal);
            if (updatedSummary.WriteCount == existing.PeerSqlWriteCount
                && updatedSummary.PassiveWriteCount == existing.PeerSqlPassiveWriteCount
                && !reasonsChanged)
            {
                continue;
            }

            _recordedCalls[hop.RecordIndex] = existing with
            {
                PeerSqlReadCount = updatedSummary.ReadCount,
                PeerSqlWriteCount = updatedSummary.WriteCount,
                PeerSqlWriteTables = updatedSummary.WriteTables,
                PeerSqlReferencedIds = updatedSummary.ReferencedIds,
                PeerSqlInsertCount = updatedSummary.InsertCount,
                PeerSqlUpdateCount = updatedSummary.UpdateCount,
                PeerSqlDeleteCount = updatedSummary.DeleteCount,
                PeerSqlMutationReferencedIds = updatedSummary.MutationReferencedIds,
                PeerSqlInsertReferencedIds = updatedSummary.InsertReferencedIds,
                PeerSqlWriteEvents = updatedSummary.WriteEvents,
                PeerSqlReadTables = updatedSummary.ReadTables,
                PeerSqlStatements = updatedSummary.Statements,
                PeerSqlPassiveWriteCount = updatedSummary.PassiveWriteCount,
                PeerSqlPassiveReasons = updatedPassiveReasons
            };
        }
    }

    private ScopedSqlCommandSummary SummarizePeerSqlCommands(
        string targetService,
        IMeshServiceHost targetHost,
        string callerIdentityKey,
        IReadOnlyList<ObservedSqlCommand> commands)
    {
        string callerScopeKey = $"{targetService}|{callerIdentityKey}";
        _observedPeerSelectTablesByServiceAndCaller.TryGetValue(
            callerScopeKey,
            out ConcurrentDictionary<string, byte>? callerObservedReads);
        _pipelinePeerInsertShapesByService.TryGetValue(
            targetService,
            out ConcurrentDictionary<string, PeerPipelineInsertShapeTracker>? serviceShapes);

        IServiceProvider? peerServices = targetHost.TryGetStartedServices();
        SecurityEntityOwnershipResolver? resolver = peerServices is not null
            ? SecurityEntityOwnershipResolver.GetOrBuild(peerServices)
            : null;
        MuonroiSecurityTestOptions? peerOptions = peerServices?.GetService<MuonroiSecurityTestOptions>();
        IEnumerable<string>? additionalPassivePatterns = peerOptions?.AdditionalPassiveWriteTablePatterns;
        IEnumerable<string>? substantiveTableOverrides = peerOptions?.SubstantiveWriteTableNames;

        return ScopedEfSqlAuditListener.SummarizeCommands(
            commands,
            cmd => WriteSinkClassifier.ClassifyWriteOperationAsPassive(
                operation: cmd.Operation,
                rawTableName: cmd.TableName,
                statementSql: cmd.CommandText,
                resolver: resolver,
                hasObservedSelectByProbingCaller: normTable =>
                    callerObservedReads is not null && callerObservedReads.ContainsKey(normTable),
                isPerRequestPipelineWrite: shapeKey =>
                    serviceShapes is not null
                    && serviceShapes.TryGetValue(shapeKey, out PeerPipelineInsertShapeTracker? tracker)
                    && tracker.IsPerRequestPipelineWrite,
                additionalPassiveWriteTablePatterns: additionalPassivePatterns,
                substantiveWriteTableNames: substantiveTableOverrides),
            maxReferencedIds: 64);
    }

    private static bool IsPeerRequestRefusedBeforeHandler(
        int statusCode,
        string? grpcStatus,
        bool hadAuthorization,
        HashSet<string> hopSelectedTables,
        string? insertTableName)
    {
        if (statusCode is 401 or 403)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(grpcStatus))
        {
            string trimmedGrpc = grpcStatus.Trim();
            // gRPC PermissionDenied (7) or Unauthenticated (16) or Unimplemented (12).
            if (trimmedGrpc is "7" or "16" or "12")
            {
                return true;
            }
        }

        if (statusCode != 404)
        {
            return false;
        }

        if (!hadAuthorization)
        {
            return true;
        }

        string normInsertTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(insertTableName ?? string.Empty);
        foreach (string selected in hopSelectedTables)
        {
            if (!string.Equals(selected, normInsertTable, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildPeerCallerIdentityKey(
        HttpRequestMessage request,
        string? tenantHeaderValue,
        bool hadAuthorization)
    {
        string authPart = "anon";
        if (request.Headers.Authorization is { } auth)
        {
            authPart = $"{auth.Scheme}:{auth.Parameter}";
        }
        else if (hadAuthorization
            && request.Headers.TryGetValues("Authorization", out IEnumerable<string>? rawAuthValues))
        {
            authPart = string.Join(",", rawAuthValues);
        }

        string? devUser = TryExtractHeaderValue(request, "X-Dev-User-Id")
            ?? TryExtractHeaderValue(request, "X-Test-User")
            ?? TryExtractHeaderValue(request, "X-User-Id");
        string? devRole = TryExtractHeaderValue(request, "X-Dev-Role")
            ?? TryExtractHeaderValue(request, "X-Test-Role");
        string tenantPart = string.IsNullOrWhiteSpace(tenantHeaderValue) ? "no-tenant" : tenantHeaderValue.Trim();
        return $"{authPart}|{tenantPart}|{devUser ?? "no-user"}|{devRole ?? "no-role"}";
    }

    private static string NormalizePeerEndpointKey(string httpMethod, string absolutePath)
    {
        string method = string.IsNullOrWhiteSpace(httpMethod) ? "GET" : httpMethod.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            return $"{method} /";
        }

        string[] segments = absolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (Guid.TryParse(seg, out _) || long.TryParse(seg, out _))
            {
                segments[i] = "{id}";
            }
        }

        return $"{method} /{string.Join('/', segments)}";
    }

    private static void AddNormalizedTable(HashSet<string> destination, string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return;
        }

        string normalized = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTable);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            destination.Add(normalized);
        }
    }

    private IMeshServiceHost GetServiceHost(string serviceName)
    {
        lock (_sync)
        {
            if (_services.TryGetValue(serviceName, out IMeshServiceHost? host))
            {
                return host;
            }
        }

        throw new KeyNotFoundException($"Service '{serviceName}' is not registered in SecurityMeshHost.");
    }

    private static bool MatchesPrefix(string absoluteUri, string normalizedPrefix)
    {
        if (!absoluteUri.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (absoluteUri.Length == normalizedPrefix.Length)
        {
            return true;
        }

        char boundary = absoluteUri[normalizedPrefix.Length];
        return boundary is '/' or '?' or '#' or ':';
    }

    private static string? TryExtractHeaderValue(HttpRequestMessage request, string headerName)
    {
        if (request.Headers.TryGetValues(headerName, out IEnumerable<string>? values))
        {
            string joined = string.Join(",", values);
            return string.IsNullOrWhiteSpace(joined) ? null : joined;
        }

        if (request.Content is not null
            && request.Content.Headers.TryGetValues(headerName, out IEnumerable<string>? contentValues))
        {
            string joined = string.Join(",", contentValues);
            return string.IsNullOrWhiteSpace(joined) ? null : joined;
        }

        return null;
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(
        HttpRequestMessage source,
        Uri targetUri,
        CancellationToken cancellationToken)
    {
        bool isGrpcRequest = source.Content?.Headers.ContentType?.MediaType?
            .StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;

        HttpRequestMessage clone = new(source.Method, targetUri)
        {
            Version = isGrpcRequest && source.Version < HttpVersion.Version20
                ? HttpVersion.Version20
                : source.Version,
            VersionPolicy = source.VersionPolicy
        };

        foreach (KeyValuePair<string, IEnumerable<string>> header in source.Headers)
        {
            if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (source.Content is not null)
        {
            byte[] payload = await source.Content
                .ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            ByteArrayContent clonedContent = new(payload);
            foreach (KeyValuePair<string, IEnumerable<string>> header in source.Content.Headers)
            {
                if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                clonedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Content = clonedContent;
        }

        return clone;
    }

    private static async Task<HttpResponseMessage> CloneResponseAsync(
        HttpResponseMessage source,
        HttpRequestMessage originalRequest,
        CancellationToken cancellationToken)
    {
        bool isGrpcResponse = source.Content?.Headers.ContentType?.MediaType?
            .StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true
            || originalRequest.Content?.Headers.ContentType?.MediaType?
                .StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;

        HttpResponseMessage clone = new(source.StatusCode)
        {
            ReasonPhrase = source.ReasonPhrase,
            Version = isGrpcResponse ? HttpVersion.Version20 : source.Version,
            RequestMessage = originalRequest
        };

        foreach (KeyValuePair<string, IEnumerable<string>> header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (source.Content is not null)
        {
            byte[] payload = await source.Content
                .ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            ByteArrayContent clonedContent = new(payload);
            foreach (KeyValuePair<string, IEnumerable<string>> header in source.Content.Headers)
            {
                if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                clonedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Content = clonedContent;
        }

        // Preserve HTTP/2 trailing headers (such as grpc-status and grpc-message) across in-process TestServer hops.
        foreach (KeyValuePair<string, IEnumerable<string>> trailer in source.TrailingHeaders)
        {
            clone.TrailingHeaders.TryAddWithoutValidation(trailer.Key, trailer.Value);
        }

        return clone;
    }

    internal static void PromoteMeshFiltersToHead(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        List<ServiceDescriptor> meshFilters = [];
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor descriptor = services[i];
            if (descriptor.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
                && (descriptor.ImplementationInstance is MeshHttpMessageHandlerBuilderFilter
                    || descriptor.ImplementationType == typeof(MeshHttpMessageHandlerBuilderFilter)))
            {
                meshFilters.Add(descriptor);
                services.RemoveAt(i);
            }
        }

        for (int i = 0; i < meshFilters.Count; i++)
        {
            services.Insert(0, meshFilters[i]);
        }
    }

    private static void RegisterMeshFilterAtHead(
        IServiceCollection services,
        MeshHttpMessageHandlerBuilderFilter meshFilter)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor descriptor = services[i];
            if (descriptor.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
                && descriptor.ImplementationInstance is MeshHttpMessageHandlerBuilderFilter existing
                && ReferenceEquals(existing.MeshHost, meshFilter.MeshHost)
                && string.Equals(existing.SourceService, meshFilter.SourceService, StringComparison.OrdinalIgnoreCase))
            {
                services.RemoveAt(i);
            }
        }

        services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(meshFilter));
    }

    private sealed record MeshHttpRouteEntry(string NormalizedBaseUri, string TargetService);

    private sealed class MeshHttpMessageHandlerBuilderFilter(
        string sourceService,
        SecurityMeshHost meshHost) : IHttpMessageHandlerBuilderFilter
    {
        internal string SourceService => sourceService;

        internal SecurityMeshHost MeshHost => meshHost;

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
        {
            ArgumentNullException.ThrowIfNull(next);

            return builder =>
            {
                next(builder);
                builder.AdditionalHandlers.Insert(0, new MeshHttpRoutingHandler(sourceService, meshHost));

                // Wrap PrimaryHandler in a non-DelegatingHandler proxy so Grpc.Net.Client's GrpcChannel cannot
                // discover an inner SocketsHttpHandler and attempt raw TCP socket connects (forcing
                // PassiveSubchannelTransport), and so direct PrimaryHandler calls also route matched mesh URIs.
                if (builder.PrimaryHandler is not null
                    && builder.PrimaryHandler is not MeshPrimaryHandlerProxy)
                {
                    builder.PrimaryHandler = new MeshPrimaryHandlerProxy(sourceService, meshHost, builder.PrimaryHandler);
                }
            };
        }
    }

    /// <summary>
    /// Direct <see cref="HttpMessageHandler"/> proxy (deliberately not a <see cref="DelegatingHandler"/>)
    /// that hides an inner <see cref="SocketsHttpHandler"/> from <c>Grpc.Net.Client</c>'s connectivity probe,
    /// routes matched mesh HTTP/gRPC requests directly to in-process peer <see cref="TestServer"/> instances,
    /// and forwards unmatched external requests to the inner primary handler.
    /// </summary>
    private sealed class MeshPrimaryHandlerProxy(
        string sourceService,
        SecurityMeshHost meshHost,
        HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: true);

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (request.RequestUri is not null
                && meshHost.TryResolveHttpRoute(sourceService, request.RequestUri, out string targetService))
            {
                return meshHost
                    .ForwardHttpInMemoryAsync(sourceService, targetService, request, cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }

            return _invoker.Send(request, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (request.RequestUri is not null
                && meshHost.TryResolveHttpRoute(sourceService, request.RequestUri, out string targetService))
            {
                return meshHost.ForwardHttpInMemoryAsync(sourceService, targetService, request, cancellationToken);
            }

            return _invoker.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _invoker.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class MeshCorrelationStartupFilter(SecurityMeshHost meshHost) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            ArgumentNullException.ThrowIfNull(next);

            return app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    string? previous = meshHost._activeCorrelationId.Value;
                    string? inboundCorrelation = TryExtractInboundCorrelationId(context);
                    if (!string.IsNullOrWhiteSpace(inboundCorrelation))
                    {
                        meshHost._activeCorrelationId.Value = inboundCorrelation;
                    }

                    try
                    {
                        await nextMiddleware().ConfigureAwait(false);
                    }
                    finally
                    {
                        meshHost._activeCorrelationId.Value = previous;
                    }
                });

                next(app);
            };
        }

        private static string? TryExtractInboundCorrelationId(HttpContext context)
        {
            if (context.Request.Headers.TryGetValue("X-Correlation-Id", out Microsoft.Extensions.Primitives.StringValues corr)
                && !string.IsNullOrWhiteSpace(corr.ToString()))
            {
                return corr.ToString();
            }

            if (context.Request.Headers.TryGetValue("traceparent", out Microsoft.Extensions.Primitives.StringValues tp)
                && !string.IsNullOrWhiteSpace(tp.ToString()))
            {
                return tp.ToString();
            }

            if (context.Request.Headers.TryGetValue("X-Request-Id", out Microsoft.Extensions.Primitives.StringValues reqId)
                && !string.IsNullOrWhiteSpace(reqId.ToString()))
            {
                return reqId.ToString();
            }

            return Activity.Current?.Id;
        }
    }

    private interface IMeshServiceHost : IAsyncDisposable, IDisposable
    {
        Uri BaseAddress { get; }

        IServiceProvider Services { get; }

        IServiceProvider? TryGetStartedServices();

        HttpClient CreateClient();

        Task EnsureWarmedUpAsync(CancellationToken cancellationToken);

        Task EnsureSeededAsync(string serviceName, CancellationToken cancellationToken);

        Task<MSecurityAuditReport> RunDeepAuditAsync(CancellationToken cancellationToken);
    }

    private sealed class MeshServiceHost<TEntryPoint>(
        string serviceName,
        MuonroiSecurityWebAppFactory<TEntryPoint> factory,
        Func<IServiceProvider, CancellationToken, Task>? seedPeerAsync,
        ILogger<SecurityMeshHost> logger) : IMeshServiceHost
        where TEntryPoint : class
    {
        private readonly SemaphoreSlim _warmupLock = new(1, 1);
        private readonly SemaphoreSlim _seedLock = new(1, 1);
        private IServiceProvider? _cachedServices;
        private bool _warmedUp;
        private bool _seeded;

        public Uri BaseAddress => factory.ClientOptions.BaseAddress;

        public IServiceProvider Services
        {
            get
            {
                IServiceProvider? cached = Volatile.Read(ref _cachedServices);
                if (cached is not null)
                {
                    return cached;
                }

                IServiceProvider started = factory.Services;
                Volatile.Write(ref _cachedServices, started);
                return started;
            }
        }

        public IServiceProvider? TryGetStartedServices() => Volatile.Read(ref _cachedServices);

        public HttpClient CreateClient()
        {
            HttpClient client = factory.CreateSecurityClient();
            if (Volatile.Read(ref _cachedServices) is null)
            {
                Volatile.Write(ref _cachedServices, factory.Services);
            }

            return client;
        }

        public async Task EnsureWarmedUpAsync(CancellationToken cancellationToken)
        {
            if (_warmedUp)
            {
                return;
            }

            await _warmupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_warmedUp)
                {
                    return;
                }

                // 1. Force eager peer host startup (Testcontainer, migrations, IHostedService bootstrappers, health preflight).
                _ = Services;

                // 2. Issue a lightweight warm-up request directly against TestServer (not recorded in MeshCrossServiceCalls)
                //    so ASP.NET Core routing, middleware, DI singletons, and TestServer pipeline are hot before the entry
                //    service dispatches its first gRPC/HTTP hop.
                using CancellationTokenSource warmupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                warmupCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    using HttpClient warmupClient = factory.CreateClient();
                    warmupClient.Timeout = TimeSpan.FromSeconds(5);
                    using HttpResponseMessage response = await warmupClient
                        .GetAsync(new Uri("/health/ready", UriKind.Relative), warmupCts.Token)
                        .ConfigureAwait(false);
                    logger.LogDebug(
                        "[SecurityMeshHost] Eager warm-up probe GET /health/ready for peer service '{ServiceName}' completed with HTTP {StatusCode}.",
                        serviceName,
                        (int)response.StatusCode);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "[SecurityMeshHost] Warm-up probe GET /health/ready for peer service '{ServiceName}' did not complete cleanly (peer host remains initialized): {Message}",
                        serviceName,
                        ex.Message);
                }

                _warmedUp = true;
            }
            finally
            {
                _warmupLock.Release();
            }
        }

        public async Task EnsureSeededAsync(string peerName, CancellationToken cancellationToken)
        {
            if (seedPeerAsync is null || _seeded)
            {
                return;
            }

            await _seedLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_seeded)
                {
                    return;
                }

                try
                {
                    await seedPeerAsync(Services, cancellationToken).ConfigureAwait(false);
                    _seeded = true;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "[SecurityMeshHost] Registered seedPeerAsync hook failed for service '{ServiceName}': {Message}",
                        peerName,
                        ex.Message);
                    throw;
                }
            }
            finally
            {
                _seedLock.Release();
            }
        }

        public Task<MSecurityAuditReport> RunDeepAuditAsync(CancellationToken cancellationToken)
        {
            factory.SecurityOptions.EnableDeepRuntimeSimulation = true;
            factory.SecurityOptions.AutoVirtualizeExternalDependencies = true;
            factory.SecurityOptions.AutoVirtualizeGrpcDownstreams = true;

            SecurityAuditOrchestrator orchestrator = Services.GetService<SecurityAuditOrchestrator>()
                ?? new SecurityAuditOrchestrator();

            return orchestrator.RunAuditAsync(factory, factory.SecurityOptions, cancellationToken);
        }

        public void Dispose()
        {
            _warmupLock.Dispose();
            _seedLock.Dispose();
            factory.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            _warmupLock.Dispose();
            _seedLock.Dispose();
            await factory.DisposeAsync().ConfigureAwait(false);
        }
    }
}
