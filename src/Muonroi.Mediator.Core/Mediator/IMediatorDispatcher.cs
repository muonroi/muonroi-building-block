namespace Muonroi.Mediator.Mediator;

/// <summary>
/// Compile-time AOT dispatcher contract implemented by source-generated dispatchers
/// (such as <c>Muonroi.Mediator.SourceGenerators</c>) to dispatch requests, notifications,
/// and streams without runtime <see cref="Type.MakeGenericType(Type[])"/> reflection.
/// </summary>
public interface IMediatorDispatcher
{
    /// <summary>
    /// Attempts to dispatch a strongly-typed request without runtime reflection.
    /// </summary>
    /// <typeparam name="TResponse">The response type produced by the request.</typeparam>
    /// <param name="request">The request instance to dispatch.</param>
    /// <param name="serviceFactory">The DI service factory for resolving handlers and pipeline behaviors.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="result">When this method returns <c>true</c>, contains the resulting response task.</param>
    /// <returns><c>true</c> if the request type was dispatched; otherwise, <c>false</c> to fall back to runtime dispatch.</returns>
    bool TrySend<TResponse>(
        IRequest<TResponse> request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken,
        out Task<TResponse> result);

    /// <summary>
    /// Attempts to publish a notification without runtime reflection.
    /// </summary>
    /// <param name="notification">The notification instance to publish.</param>
    /// <param name="serviceFactory">The DI service factory for resolving notification handlers.</param>
    /// <param name="strategy">The dispatch strategy to apply across multiple handlers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="result">When this method returns <c>true</c>, contains the publish task.</param>
    /// <returns><c>true</c> if the notification type was dispatched; otherwise, <c>false</c> to fall back to runtime dispatch.</returns>
    bool TryPublish(
        INotification notification,
        ServiceFactory serviceFactory,
        MNotificationStrategy strategy,
        CancellationToken cancellationToken,
        out Task result);

    /// <summary>
    /// Attempts to create a response stream for a stream request without runtime reflection.
    /// </summary>
    /// <typeparam name="TResponse">The item type yielded by the stream.</typeparam>
    /// <param name="request">The stream request instance.</param>
    /// <param name="serviceFactory">The DI service factory for resolving the stream handler.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="result">When this method returns <c>true</c>, contains the async response stream.</param>
    /// <returns><c>true</c> if the stream request type was dispatched; otherwise, <c>false</c> to fall back to runtime dispatch.</returns>
    bool TryCreateStream<TResponse>(
        IStreamRequest<TResponse> request,
        ServiceFactory serviceFactory,
        CancellationToken cancellationToken,
        out IAsyncEnumerable<TResponse> result);
}
