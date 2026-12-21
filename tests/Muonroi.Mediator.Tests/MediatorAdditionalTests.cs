namespace Muonroi.Mediator.Tests;

public class MediatorAdditionalTests
{
    private class ThrowingHandler : IRequestHandler<MediatorTests.PingRequest, string>
    {
        public Task<string> Handle(MediatorTests.PingRequest request, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("fail");
        }
    }

    [Fact]
    public async Task Send_Handler_Throws_Propagates()
    {
        ServiceCollection services = [];
        services.AddSingleton<IList<string>>([]);
        services.AddMediator(typeof(MediatorTests).Assembly);
        services.AddTransient<IRequestHandler<MediatorTests.PingRequest, string>, ThrowingHandler>();

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMediator mediator = serviceProvider.GetRequiredService<IMediator>();

        // v2: no TargetInvocationException wrapping — exception propagates directly (no reflection on hot path)
        await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.Send(new MediatorTests.PingRequest()));
    }

    [Fact]
    public async Task SendDynamic_Returns_Result()
    {
        ServiceCollection services = [];
        services.AddSingleton<IList<string>>([]);
        services.AddMediator(typeof(MediatorTests).Assembly);

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMediator mediator = serviceProvider.GetRequiredService<IMediator>();

        MediatorTests.PingRequest request = new()
        {
            Message = "!"
        };

        object? result = await mediator.Send(request);

        Assert.Equal("Pong!", result);
    }

    [Fact]
    public async Task SendDynamic_No_Handler_Throws()
    {
        MMediator mediator = new(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.Send(new MediatorTests.PingRequest()));
    }

    [Fact]
    public async Task SendDynamic_Wrong_Type_Throws()
    {
        MMediator mediator = new(_ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => mediator.Send(new object()));
    }

    private class PingVoid : IRequest
    {
    }

    private class PingVoidHandler : IRequestHandler<PingVoid, Unit>
    {
        public static bool Called;

        public Task<Unit> Handle(PingVoid request, CancellationToken cancellationToken)
        {
            Called = true;
            return Task.FromResult(Unit.Value);
        }
    }

    [Fact]
    public async Task Send_NonGeneric_Request_Works()
    {
        ServiceCollection services = [];
        services.AddSingleton<IList<string>>([]);
        services.AddMediator(typeof(MediatorTests).Assembly, typeof(MediatorAdditionalTests).Assembly);
        services.AddTransient<IRequestHandler<PingVoid, Unit>, PingVoidHandler>();

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMediator mediator = serviceProvider.GetRequiredService<IMediator>();

        await mediator.Send(new PingVoid());

        Assert.True(PingVoidHandler.Called);
    }

    private class ThrowingStreamRequest : IStreamRequest<int>
    {
    }

    private class ThrowingStreamHandler : IStreamRequestHandler<ThrowingStreamRequest, int>
    {
#pragma warning disable CS0162
        public async IAsyncEnumerable<int> Handle(
            ThrowingStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("fail");
            yield break;
        }
#pragma warning restore CS0162
    }

    [Fact]
    public async Task CreateStream_Handler_Throws_Propagates()
    {
        ServiceCollection services = [];
        services.AddMediator(typeof(MediatorTests).Assembly, typeof(MediatorAdditionalTests).Assembly);
        services.AddTransient<IStreamRequestHandler<ThrowingStreamRequest, int>, ThrowingStreamHandler>();

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMediator mediator = serviceProvider.GetRequiredService<IMediator>();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (int _ in mediator.CreateStream(new ThrowingStreamRequest()))
            {
            }
        });
    }

    private class ThrowingHandlerDynamic : IRequestHandler<MediatorTests.PingRequest, string>
    {
        public Task<string> Handle(MediatorTests.PingRequest request, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("fail");
        }
    }

    [Fact]
    public async Task SendDynamic_Handler_Throws_Propagates()
    {
        ServiceCollection services = [];
        services.AddSingleton<IList<string>>([]);
        services.AddMediator(typeof(MediatorTests).Assembly);
        services.AddTransient<IRequestHandler<MediatorTests.PingRequest, string>, ThrowingHandlerDynamic>();

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMediator mediator = serviceProvider.GetRequiredService<IMediator>();

        // v2: no TargetInvocationException wrapping — exception propagates directly
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mediator.Send((object)new MediatorTests.PingRequest()));
    }

    [Fact]
    public async Task SendDynamic_WithOtherGenericAndNonGenericInterfaces_ResolvesRequestCorrectly()
    {
        ServiceCollection services = [];
        services.AddMMediator();
        services.AddTransient<IRequestHandler<MultiInterfaceRequest, string>, MultiInterfaceHandler>();

        using ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        object? result = await mediator.Send((object)new MultiInterfaceRequest("multi"));
        result.Should().Be("multi-handled");

        // Also test a non-request object that implements a generic interface (IEnumerable<int> / IList<int>)
        Func<Task> badGeneric = () => mediator.Send((object)new List<int> { 1, 2 });
        await badGeneric.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Publish_WithStrategyOverload_SupportsSequentialParallelWaitAllParallelNoWaitAndNullHandlers()
    {
        MMediator nullHandlerMediator = new(_ => null);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => nullHandlerMediator.Publish<StrategyNotification>(null!, MNotificationStrategy.Sequential));

        // Null IEnumerable<INotificationHandler<T>> returns gracefully
        await nullHandlerMediator.Publish(new StrategyNotification("none", MNotificationStrategy.Sequential), MNotificationStrategy.Sequential);

        // Handlers tracking calls
        ConcurrentBag<string> called = [];
        TaskCompletionSource<bool> h1NoWaitDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> h2NoWaitDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ServiceCollection services = [];
        services.AddMMediator();
        services.AddTransient<INotificationHandler<StrategyNotification>>(_ => new RecordingNotificationHandler("h1", called, h1NoWaitDone));
        services.AddTransient<INotificationHandler<StrategyNotification>>(_ => new RecordingNotificationHandler("h2", called, h2NoWaitDone));

        using ServiceProvider provider = services.BuildServiceProvider();
        MMediator mediator = (MMediator)provider.GetRequiredService<IMediator>();

        // 1. Explicit ParallelWaitAll
        await mediator.Publish(new StrategyNotification("p-wait", MNotificationStrategy.Sequential), MNotificationStrategy.ParallelWaitAll);
        called.Should().Contain(["h1:p-wait", "h2:p-wait"]);

        // 2. Explicit Sequential
        called.Clear();
        await mediator.Publish(new StrategyNotification("seq", MNotificationStrategy.ParallelWaitAll), MNotificationStrategy.Sequential);
        called.Should().Contain(["h1:seq", "h2:seq"]);

        // 3. Explicit ParallelNoWait
        called.Clear();
        await mediator.Publish(new StrategyNotification("no-wait", MNotificationStrategy.Sequential), MNotificationStrategy.ParallelNoWait);
        Task allNoWait = Task.WhenAll(h1NoWaitDone.Task, h2NoWaitDone.Task);
        Task completed = await Task.WhenAny(allNoWait, Task.Delay(TimeSpan.FromSeconds(5)));
        completed.Should().Be(allNoWait);

        // 4. Out-of-range enum value covers switch default branch
        called.Clear();
        await mediator.Publish(new StrategyNotification("unknown", MNotificationStrategy.Sequential), (MNotificationStrategy)99);
        called.Should().BeEmpty();

        // 5. Generic Publish<T> reads IMStrategyNotification.Strategy
        await mediator.Publish(new StrategyNotification("from-iface", MNotificationStrategy.ParallelWaitAll));
        called.Should().Contain(["h1:from-iface", "h2:from-iface"]);
    }

    [Fact]
    public async Task PublishObject_HandlesNullPlainAndStrategyNotifications()
    {
        ConcurrentBag<string> called = [];

        ServiceCollection services = [];
        services.AddMMediator();
        services.AddTransient<INotificationHandler<PlainObjectNotification>>(_ => new PlainNotificationHandler(called));
        services.AddTransient<INotificationHandler<StrategyNotification>>(_ => new RecordingNotificationHandler("obj", called, null));

        using ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        await Assert.ThrowsAsync<ArgumentNullException>(() => mediator.Publish((object)null!));

        await mediator.Publish((object)new PlainObjectNotification("plain-1"));
        await mediator.Publish((object)new StrategyNotification("strat-1", MNotificationStrategy.ParallelWaitAll));

        called.Should().Contain("plain:plain-1");
        called.Should().Contain("obj:strat-1");
    }

    [Fact]
    public async Task CreateStreamObject_ValidatesNullNonStreamAndYieldsItems()
    {
        ServiceCollection services = [];
        services.AddMMediator();
        services.AddTransient<IStreamRequestHandler<MultiInterfaceStreamRequest, int>, MultiInterfaceStreamHandler>();

        using ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        Action nullCall = () => mediator.CreateStream((object)null!);
        nullCall.Should().Throw<ArgumentNullException>();

        Action plainObjectCall = () => mediator.CreateStream(new object());
        plainObjectCall.Should().Throw<InvalidOperationException>();

        Action otherGenericCall = () => mediator.CreateStream(new List<int>());
        otherGenericCall.Should().Throw<InvalidOperationException>();

        List<object?> items = [];
        await foreach (object? item in mediator.CreateStream((object)new MultiInterfaceStreamRequest(3)))
        {
            items.Add(item);
        }

        items.Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task CreateStream_EarlyBreak_DisposesCleanly()
    {
        ServiceCollection services = [];
        services.AddMMediator();
        services.AddTransient<IStreamRequestHandler<MultiInterfaceStreamRequest, int>, MultiInterfaceStreamHandler>();

        using ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        List<int> items = [];
        await foreach (int item in mediator.CreateStream(new MultiInterfaceStreamRequest(5)))
        {
            items.Add(item);
            if (items.Count == 2)
            {
                break;
            }
        }

        items.Should().Equal(0, 1);

        // Also empty stream (0 items)
        List<int> empty = [];
        await foreach (int item in mediator.CreateStream(new MultiInterfaceStreamRequest(0)))
        {
            empty.Add(item);
        }

        empty.Should().BeEmpty();
    }

    private sealed class MultiInterfaceRequest(string value) : IDisposable, IComparable<MultiInterfaceRequest>, IRequest<string>
    {
        public string Value { get; } = value;
        public void Dispose() { }
        public int CompareTo(MultiInterfaceRequest? other) => string.CompareOrdinal(Value, other?.Value);
    }

    private sealed class MultiInterfaceHandler : IRequestHandler<MultiInterfaceRequest, string>
    {
        public Task<string> Handle(MultiInterfaceRequest request, CancellationToken cancellationToken)
            => Task.FromResult($"{request.Value}-handled");
    }

    private sealed record PlainObjectNotification(string Message) : INotification;

    private sealed class PlainNotificationHandler(ConcurrentBag<string> called) : INotificationHandler<PlainObjectNotification>
    {
        public Task Handle(PlainObjectNotification notification, CancellationToken cancellationToken)
        {
            called.Add($"plain:{notification.Message}");
            return Task.CompletedTask;
        }
    }

    private sealed record StrategyNotification(string Message, MNotificationStrategy Strategy) : IMStrategyNotification;

    private sealed class RecordingNotificationHandler(
        string name,
        ConcurrentBag<string> called,
        TaskCompletionSource<bool>? signalOnNoWait) : INotificationHandler<StrategyNotification>
    {
        public Task Handle(StrategyNotification notification, CancellationToken cancellationToken)
        {
            called.Add($"{name}:{notification.Message}");
            if (notification.Message == "no-wait")
            {
                signalOnNoWait?.TrySetResult(true);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class MultiInterfaceStreamRequest(int count) : IDisposable, IComparable<MultiInterfaceStreamRequest>, IStreamRequest<int>
    {
        public int Count { get; } = count;
        public void Dispose() { }
        public int CompareTo(MultiInterfaceStreamRequest? other) => Count.CompareTo(other?.Count ?? 0);
    }

    private sealed class MultiInterfaceStreamHandler : IStreamRequestHandler<MultiInterfaceStreamRequest, int>
    {
        public async IAsyncEnumerable<int> Handle(
            MultiInterfaceStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (int i = 0; i < request.Count; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }
    }
}
