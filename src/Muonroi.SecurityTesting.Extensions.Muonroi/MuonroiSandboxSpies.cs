using System.Linq.Expressions;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.Messaging.Abstractions.Contracts;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Open-generic <see cref="IMessageRouter{TMessage}"/> spy that captures outgoing messages in memory
/// without requiring an external broker.
/// </summary>
/// <typeparam name="TMessage">Message type.</typeparam>
public sealed class SandboxMessageRouterSpy<TMessage> : IMessageRouter<TMessage>
    where TMessage : class
{
    private readonly SandboxMessageRouterSpy _recorder;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxMessageRouterSpy{TMessage}"/> class.
    /// </summary>
    /// <param name="recorder">Shared singleton message recorder.</param>
    public SandboxMessageRouterSpy(SandboxMessageRouterSpy recorder)
    {
        _recorder = MGuard.NotNull(recorder);
    }

    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public string Code => "Muonroi.SecurityTesting.SandboxMessageRouterSpy";

    /// <inheritdoc />
    public Task<IRoutingDecision> RouteAsync(
        TMessage message,
        IRoutingContext context,
        CancellationToken ct = default)
    {
        MGuard.NotNull(message);
        MGuard.NotNull(context);

        _recorder.Record(new SandboxRoutedMessageRecord(
            typeof(TMessage).FullName ?? typeof(TMessage).Name,
            message,
            context.TenantId,
            context.CorrelationId,
            DateTimeOffset.UtcNow));

        return Task.FromResult(RoutingDecision.PassThrough);
    }
}

/// <summary>
/// Deterministic in-memory <see cref="IBackgroundJobScheduler"/> adapter that forwards scheduled
/// and recurring job invocations into a shared <see cref="SandboxBackgroundJobSpy"/> recorder.
/// </summary>
public sealed class MuonroiSandboxBackgroundJobScheduler : IBackgroundJobScheduler
{
    private readonly SandboxBackgroundJobSpy _recorder;

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiSandboxBackgroundJobScheduler"/> class.
    /// </summary>
    /// <param name="recorder">Shared singleton background job recorder.</param>
    public MuonroiSandboxBackgroundJobScheduler(SandboxBackgroundJobSpy recorder)
    {
        _recorder = MGuard.NotNull(recorder);
    }

    /// <inheritdoc />
    public string Enqueue<T>(Expression<Func<T, Task>> methodCall)
        => _recorder.Enqueue<T>(methodCall);

    /// <inheritdoc />
    public string Schedule<T>(Expression<Func<T, Task>> methodCall, DateTimeOffset enqueueAt)
        => _recorder.Schedule<T>(methodCall, enqueueAt);

    /// <inheritdoc />
    public void AddOrUpdateRecurring<T>(
        string recurringJobId,
        Expression<Func<T, Task>> methodCall,
        string cronExpression)
        => _recorder.AddOrUpdateRecurring<T>(recurringJobId, methodCall, cronExpression);

    /// <inheritdoc />
    public void RemoveRecurring(string recurringJobId)
        => _recorder.RemoveRecurring(recurringJobId);
}
