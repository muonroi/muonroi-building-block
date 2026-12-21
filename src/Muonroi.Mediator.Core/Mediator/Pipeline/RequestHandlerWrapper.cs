namespace Muonroi.Mediator.Mediator.Pipeline;

/// <summary>
/// Non-generic base used as dictionary value so the cache is typed uniformly.
/// </summary>
internal abstract class RequestHandlerBase
{
    public abstract Task<object?> Handle(
        object request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken);
}

/// <summary>
/// Strongly-typed request handler wrapper.
/// Created once per (TRequest, TResponse) pair and cached in <see cref="RequestHandlerWrapperCache"/>.
/// On the hot path there is NO reflection — only direct interface dispatch.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
internal sealed class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerBase
    where TRequest : IRequest<TResponse>
{
    public override async Task<object?> Handle(
        object request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken)
    {
        TResponse result = await HandleTyped((TRequest)request, serviceFactory, cancellationToken);
        return result;
    }

    private static async Task<TResponse> HandleTyped(
        TRequest request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken)
    {
        IRequestHandler<TRequest, TResponse> handler =
            (IRequestHandler<TRequest, TResponse>?)serviceFactory(typeof(IRequestHandler<TRequest, TResponse>))
            ?? throw new InvalidOperationException(
                $"No handler registered for request type '{typeof(TRequest).FullName}'. " +
                $"Register an IRequestHandler<{typeof(TRequest).Name},{typeof(TResponse).Name}> in DI.");

        RequestHandlerDelegate<TResponse> handlerDelegate = () =>
            handler.Handle(request, cancellationToken);

        IEnumerable<IPipelineBehavior<TRequest, TResponse>>? behaviors =
            serviceFactory(typeof(IEnumerable<IPipelineBehavior<TRequest, TResponse>>))
            as IEnumerable<IPipelineBehavior<TRequest, TResponse>>;

        if (behaviors != null)
        {
            foreach (IPipelineBehavior<TRequest, TResponse> behavior in behaviors.Reverse())
            {
                RequestHandlerDelegate<TResponse> next = handlerDelegate;
                handlerDelegate = () => behavior.Handle(request, next, cancellationToken);
            }
        }

        return await handlerDelegate();
    }
}

/// <summary>
/// Non-generic base for notification wrappers.
/// </summary>
internal abstract class NotificationHandlerWrapperBase
{
    public abstract Task Handle(
        object notification,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken,
        MNotificationStrategy strategy);
}

/// <summary>
/// Strongly-typed notification handler wrapper with strategy-aware dispatch.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
internal sealed class NotificationHandlerWrapperImpl<TNotification> : NotificationHandlerWrapperBase
    where TNotification : INotification
{
    public override async Task Handle(
        object notification,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken,
        MNotificationStrategy strategy)
    {
        IEnumerable<INotificationHandler<TNotification>>? handlers =
            serviceFactory(typeof(IEnumerable<INotificationHandler<TNotification>>))
            as IEnumerable<INotificationHandler<TNotification>>;

        if (handlers == null) return;

        INotificationHandler<TNotification>[] handlerArray = [.. handlers];
        TNotification typedNotification = (TNotification)notification;

        switch (strategy)
        {
            case Interfaces.MNotificationStrategy.Sequential:
                foreach (INotificationHandler<TNotification> h in handlerArray)
                    await h.Handle(typedNotification, cancellationToken);
                break;

            case Interfaces.MNotificationStrategy.ParallelWaitAll:
                await Task.WhenAll(handlerArray.Select(h => h.Handle(typedNotification, cancellationToken)));
                break;

            case Interfaces.MNotificationStrategy.ParallelNoWait:
                foreach (INotificationHandler<TNotification> h in handlerArray)
                    _ = Task.Run(() => h.Handle(typedNotification, cancellationToken), cancellationToken);
                break;
        }
    }
}

/// <summary>
/// Non-generic base for stream request wrappers.
/// </summary>
internal abstract class StreamHandlerWrapperBase
{
    public abstract IAsyncEnumerable<object?> CreateStream(
        object request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken);
}

/// <summary>
/// Strongly-typed stream handler wrapper.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
internal sealed class StreamHandlerWrapperImpl<TRequest, TResponse> : StreamHandlerWrapperBase
    where TRequest : IStreamRequest<TResponse>
{
    public override async IAsyncEnumerable<object?> CreateStream(
        object request,
        ServiceFactory serviceFactory,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IStreamRequestHandler<TRequest, TResponse>? handler =
            (IStreamRequestHandler<TRequest, TResponse>?)serviceFactory(typeof(IStreamRequestHandler<TRequest, TResponse>));

        if (handler == null) yield break;

        await foreach (TResponse item in handler.Handle((TRequest)request, cancellationToken).WithCancellation(cancellationToken))
        {
            yield return item;
        }
    }
}

/// <summary>
/// Thread-safe fallback cache: RequestType → RequestHandlerBase (compiled wrapper).
/// Populated lazily on first call when no compile-time <see cref="IMediatorDispatcher"/> handles the request.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
internal static class RequestHandlerWrapperCache
{
    private static readonly ConcurrentDictionary<Type, RequestHandlerBase> _requestCache = new();
    private static readonly ConcurrentDictionary<Type, NotificationHandlerWrapperBase> _notificationCache = new();
    private static readonly ConcurrentDictionary<Type, StreamHandlerWrapperBase> _streamCache = new();

    public static RequestHandlerBase GetOrCreate<TResponse>(Type requestType)
    {
        return GetOrCreate(requestType, typeof(TResponse));
    }

    public static RequestHandlerBase GetOrCreate(Type requestType, Type responseType)
    {
        return _requestCache.GetOrAdd(requestType, CreateRequestWrapper, responseType);
    }

    public static NotificationHandlerWrapperBase GetOrCreateNotification(Type notificationType)
    {
        return _notificationCache.GetOrAdd(notificationType, CreateNotificationWrapper);
    }

    public static StreamHandlerWrapperBase GetOrCreateStream<TResponse>(Type requestType)
    {
        return GetOrCreateStream(requestType, typeof(TResponse));
    }

    public static StreamHandlerWrapperBase GetOrCreateStream(Type requestType, Type responseType)
    {
        return _streamCache.GetOrAdd(requestType, CreateStreamWrapper, responseType);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the request.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the request.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "RequestHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "RequestHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    private static RequestHandlerBase CreateRequestWrapper(Type requestType, Type responseType)
    {
        Type wrapperType = typeof(RequestHandlerWrapperImpl<,>).MakeGenericType(requestType, responseType);
        return Activator.CreateInstance(wrapperType) as RequestHandlerBase
            ?? throw new InvalidOperationException($"Failed to instantiate request wrapper '{wrapperType.FullName}'.");
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the notification.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the notification.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "NotificationHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "NotificationHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    private static NotificationHandlerWrapperBase CreateNotificationWrapper(Type notificationType)
    {
        Type wrapperType = typeof(NotificationHandlerWrapperImpl<>).MakeGenericType(notificationType);
        return Activator.CreateInstance(wrapperType) as NotificationHandlerWrapperBase
            ?? throw new InvalidOperationException($"Failed to instantiate notification wrapper '{wrapperType.FullName}'.");
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the stream request.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Dynamic wrapper fallback is only used when no compile-time IMediatorDispatcher handles the stream request.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "StreamHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "StreamHandlerWrapperImpl has a public parameterless constructor preserved when fallback is used.")]
    private static StreamHandlerWrapperBase CreateStreamWrapper(Type requestType, Type responseType)
    {
        Type wrapperType = typeof(StreamHandlerWrapperImpl<,>).MakeGenericType(requestType, responseType);
        return Activator.CreateInstance(wrapperType) as StreamHandlerWrapperBase
            ?? throw new InvalidOperationException($"Failed to instantiate stream wrapper '{wrapperType.FullName}'.");
    }
}
