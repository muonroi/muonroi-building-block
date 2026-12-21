namespace Muonroi.Mediator.Mediator;

/// <summary>Delegate used by MMediator to resolve services from the DI container.</summary>
public delegate object? ServiceFactory(Type serviceType);

/// <summary>
/// Default <see cref="IMediator"/> implementation.
/// When a compile-time <see cref="IMediatorDispatcher"/> (from <c>Muonroi.Mediator.SourceGenerators</c>) is
/// registered or supplied, <see cref="Send{MResponse}(IRequest{MResponse}, CancellationToken)"/>,
/// <see cref="Publish{TNotification}(TNotification, CancellationToken)"/>, and
/// <see cref="CreateStream{MResponse}(IStreamRequest{MResponse}, CancellationToken)"/> dispatch with zero
/// <see cref="Type.MakeGenericType(Type[])"/> reflection (full NativeAOT compatibility), falling back seamlessly
/// to the cached wrapper pipeline for any unhandled runtime type.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0002", Justification = "Mediator pipeline uses unconstrained generics and object? casts where runtime response values may be null for nullable TResponse.")]
public class MMediator : IMediator
{
    private readonly ServiceFactory _serviceFactory;
    private readonly IMediatorDispatcher? _dispatcher;

    /// <summary>
    /// Initializes a new instance of <see cref="MMediator"/>.
    /// </summary>
    /// <param name="serviceFactory">Delegate used to resolve handlers, behaviors, and optional dispatchers from DI.</param>
    /// <param name="dispatcher">Optional compile-time AOT dispatcher; when omitted, resolved lazily from <paramref name="serviceFactory"/> if registered.</param>
    public MMediator(ServiceFactory serviceFactory, IMediatorDispatcher? dispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);
        _serviceFactory = serviceFactory;
        _dispatcher = dispatcher;
    }

    private IMediatorDispatcher? ResolveDispatcher()
    {
        return _dispatcher ?? _serviceFactory(typeof(IMediatorDispatcher)) as IMediatorDispatcher;
    }

    // ───────────────────────────── Send ─────────────────────────────

    /// <summary>
    /// Executes the Send{MResponse} operation.
    /// </summary>
    public Task<MResponse> Send<MResponse>(
        IRequest<MResponse> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ResolveDispatcher() is { } dispatcher &&
            dispatcher.TrySend(request, _serviceFactory, cancellationToken, out Task<MResponse> dispatched))
        {
            return dispatched;
        }

        return SendFallbackAsync(request, cancellationToken);
    }

    private async Task<MResponse> SendFallbackAsync<MResponse>(
        IRequest<MResponse> request,
        CancellationToken cancellationToken)
    {
        Type requestType = request.GetType();
        RequestHandlerBase wrapper = RequestHandlerWrapperCache.GetOrCreate<MResponse>(requestType);
        object? result = await wrapper.Handle(request, _serviceFactory, cancellationToken);
        return (MResponse)result!;
    }

    /// <summary>
    /// Executes the Send{TRequest} operation.
    /// </summary>
    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
        where TRequest : IRequest
    {
        ArgumentNullException.ThrowIfNull(request);
        return Send((IRequest<Unit>)request, cancellationToken);
    }

    /// <summary>
    /// Executes the Send operation.
    /// </summary>
    public Task<object?> Send(object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        Type requestType = request.GetType();
        Type? responseType = FindGenericInterfaceArgument(requestType, typeof(IRequest<>));

        if (responseType == null)
        {
            throw new InvalidOperationException(
                $"Object of type {requestType.Name} does not implement IRequest<T>.");
        }

        RequestHandlerBase wrapper = RequestHandlerWrapperCache.GetOrCreate(requestType, responseType);
        return wrapper.Handle(request, _serviceFactory, cancellationToken);
    }

    // ───────────────────────────── Publish ─────────────────────────────

    /// <summary>
    /// Executes the Publish{TNotification} operation.
    /// </summary>
    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        ArgumentNullException.ThrowIfNull(notification);
        MNotificationStrategy strategy = notification is IMStrategyNotification s
            ? s.Strategy
            : MNotificationStrategy.Sequential;
        return PublishInternal(notification, strategy, cancellationToken);
    }

    /// <summary>
    /// Executes the Publish{TNotification} operation with an explicit dispatch strategy.
    /// </summary>
    public Task Publish<TNotification>(TNotification notification, MNotificationStrategy strategy,
        CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        ArgumentNullException.ThrowIfNull(notification);
        return PublishInternal(notification, strategy, cancellationToken);
    }

    /// <summary>
    /// Executes the Publish operation.
    /// </summary>
    public Task Publish(object notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification is not INotification typedNotification)
        {
            throw new InvalidOperationException("Notification does not implement INotification.");
        }

        MNotificationStrategy strategy = typedNotification is IMStrategyNotification s
            ? s.Strategy
            : MNotificationStrategy.Sequential;
        return PublishInternal(typedNotification, strategy, cancellationToken);
    }

    private Task PublishInternal(
        INotification notification,
        MNotificationStrategy strategy,
        CancellationToken cancellationToken)
    {
        if (ResolveDispatcher() is { } dispatcher &&
            dispatcher.TryPublish(notification, _serviceFactory, strategy, cancellationToken, out Task dispatched))
        {
            return dispatched;
        }

        NotificationHandlerWrapperBase wrapper = RequestHandlerWrapperCache.GetOrCreateNotification(notification.GetType());
        return wrapper.Handle(notification, _serviceFactory, cancellationToken, strategy);
    }

    // ───────────────────────────── CreateStream ─────────────────────────────

    /// <summary>
    /// Executes the Create Stream{MResponse} operation.
    /// </summary>
    public IAsyncEnumerable<MResponse> CreateStream<MResponse>(
        IStreamRequest<MResponse> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ResolveDispatcher() is { } dispatcher &&
            dispatcher.TryCreateStream(request, _serviceFactory, cancellationToken, out IAsyncEnumerable<MResponse> dispatched))
        {
            return dispatched;
        }

        Type requestType = request.GetType();
        StreamHandlerWrapperBase wrapper = RequestHandlerWrapperCache.GetOrCreateStream<MResponse>(requestType);

        return YieldStream<MResponse>(wrapper.CreateStream(request, _serviceFactory, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Executes the Create Stream operation.
    /// </summary>
    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        Type requestType = request.GetType();
        Type? responseType = FindGenericInterfaceArgument(requestType, typeof(IStreamRequest<>));

        if (responseType == null)
        {
            throw new InvalidOperationException(
                $"Object of type {requestType.Name} does not implement IStreamRequest<T>.");
        }

        StreamHandlerWrapperBase wrapper = RequestHandlerWrapperCache.GetOrCreateStream(requestType, responseType);
        return wrapper.CreateStream(request, _serviceFactory, cancellationToken);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Runtime object-typed Send/CreateStream fallback inspects interfaces only when strongly-typed AOT dispatch is not used.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Runtime object-typed Send/CreateStream fallback inspects interfaces only when strongly-typed AOT dispatch is not used.")]
    private static Type? FindGenericInterfaceArgument(Type targetType, Type openGenericInterface)
    {
        foreach (Type iface in targetType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == openGenericInterface)
            {
                return iface.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static async IAsyncEnumerable<T> YieldStream<T>(
        IAsyncEnumerable<object?> stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (object? item in stream.WithCancellation(cancellationToken))
        {
            yield return (T)item!;
        }
    }
}
