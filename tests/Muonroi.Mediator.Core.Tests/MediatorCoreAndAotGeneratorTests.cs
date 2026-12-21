namespace Muonroi.Mediator.Core.Tests;

// ───────────────────────────── Shared test fixtures (accessible to source generator) ─────────────────────────────

public sealed class ExecutionLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public void Add(string entry) => _entries.Enqueue(entry);

    public IReadOnlyList<string> Snapshot() => [.. _entries];
}

public sealed record AotEchoRequest(string Message) : IRequest<string>;

public sealed class AotEchoHandler(ExecutionLog? log = null) : IRequestHandler<AotEchoRequest, string>
{
    public Task<string> Handle(AotEchoRequest request, CancellationToken cancellationToken)
    {
        log?.Add($"handler:{request.Message}");
        return Task.FromResult($"echo:{request.Message}");
    }
}

public sealed record AotVoidCommand(string Tag) : IRequest;

public sealed class AotVoidCommandHandler(ExecutionLog log) : IRequestHandler<AotVoidCommand>
{
    public Task<Unit> Handle(AotVoidCommand request, CancellationToken cancellationToken)
    {
        log.Add($"void:{request.Tag}");
        return Unit.Task;
    }
}

public sealed record AotSequentialNotification(string Payload) : INotification;

public sealed class AotSeqNotificationHandlerA(ExecutionLog log) : INotificationHandler<AotSequentialNotification>
{
    public async Task Handle(AotSequentialNotification notification, CancellationToken cancellationToken)
    {
        log.Add($"seq-a-start:{notification.Payload}");
        await Task.Yield();
        log.Add($"seq-a-end:{notification.Payload}");
    }
}

public sealed class AotSeqNotificationHandlerB(ExecutionLog log) : INotificationHandler<AotSequentialNotification>
{
    public Task Handle(AotSequentialNotification notification, CancellationToken cancellationToken)
    {
        log.Add($"seq-b:{notification.Payload}");
        return Task.CompletedTask;
    }
}

public sealed class ParallelBarrier
{
    public TaskCompletionSource<bool> HandlerAEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> HandlerBEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed record AotParallelNotification(string Payload) : IMStrategyNotification
{
    public MNotificationStrategy Strategy => MNotificationStrategy.ParallelWaitAll;
}

public sealed class AotParallelNotificationHandlerA(ParallelBarrier barrier, ExecutionLog log)
    : INotificationHandler<AotParallelNotification>
{
    public async Task Handle(AotParallelNotification notification, CancellationToken cancellationToken)
    {
        barrier.HandlerAEntered.TrySetResult(true);
        Task completed = await Task.WhenAny(barrier.HandlerBEntered.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
        completed.Should().BeSameAs(barrier.HandlerBEntered.Task, "ParallelWaitAll must run handlers concurrently");
        log.Add($"par-a:{notification.Payload}");
    }
}

public sealed class AotParallelNotificationHandlerB(ParallelBarrier barrier, ExecutionLog log)
    : INotificationHandler<AotParallelNotification>
{
    public async Task Handle(AotParallelNotification notification, CancellationToken cancellationToken)
    {
        barrier.HandlerBEntered.TrySetResult(true);
        Task completed = await Task.WhenAny(barrier.HandlerAEntered.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
        completed.Should().BeSameAs(barrier.HandlerAEntered.Task, "ParallelWaitAll must run handlers concurrently");
        log.Add($"par-b:{notification.Payload}");
    }
}

public sealed record AotCountStreamRequest(int Count) : IStreamRequest<int>;

public sealed class AotCountStreamHandler : IStreamRequestHandler<AotCountStreamRequest, int>
{
    public async IAsyncEnumerable<int> Handle(
        AotCountStreamRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (int i = 1; i <= request.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return i * 10;
        }
    }
}

public sealed record AotPipelineRequest(string Input, bool ShouldThrow = false) : IRequest<string>;

public sealed class AotPipelineRequestHandler(ExecutionLog log) : IRequestHandler<AotPipelineRequest, string>
{
    public Task<string> Handle(AotPipelineRequest request, CancellationToken cancellationToken)
    {
        log.Add("handler");
        if (request.ShouldThrow)
        {
            throw new InvalidOperationException($"boom:{request.Input}");
        }

        return Task.FromResult($"ok:{request.Input}");
    }
}

public sealed class AotPipelinePreProcessor(ExecutionLog log) : IRequestPreProcessor<AotPipelineRequest>
{
    public Task ProcessAsync(AotPipelineRequest request, CancellationToken cancellationToken = default)
    {
        log.Add($"pre:{request.Input}");
        return Task.CompletedTask;
    }
}

public sealed class AotPipelinePostProcessor(ExecutionLog log) : IRequestPostProcessor<AotPipelineRequest, string>
{
    public Task ProcessAsync(AotPipelineRequest request, string response, CancellationToken cancellationToken = default)
    {
        log.Add($"post:{response}");
        return Task.CompletedTask;
    }
}

public sealed class AotPipelineExceptionHandler(ExecutionLog log)
    : IRequestExceptionHandler<AotPipelineRequest, string, Exception>
{
    public Task HandleAsync(
        AotPipelineRequest request,
        Exception exception,
        RequestExceptionHandlerState<string> state,
        CancellationToken cancellationToken = default)
    {
        log.Add($"ex:{exception.Message}");
        state.SetHandled($"recovered:{request.Input}");
        return Task.CompletedTask;
    }
}

public sealed class OrderedTagBehavior<TRequest, TResponse>(ExecutionLog log, string tag)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        log.Add($"{tag}:before");
        TResponse response = await next();
        log.Add($"{tag}:after");
        return response;
    }
}

// ───────────────────────────── Tests ─────────────────────────────

public class MediatorCoreAndAotGeneratorTests
{
    [Fact]
    public void MediatorCoreAssembly_HasZeroThirdPartyAndZeroNonMediatorMuonroiDependencies()
    {
        Assembly coreAssembly = typeof(MMediator).Assembly;
        AssemblyName[] references = coreAssembly.GetReferencedAssemblies();

        string[] referencedNames = [.. references.Select(static r => r.Name ?? string.Empty)];

        // Zero third-party dependencies (e.g. FluentValidation, Scrutor, Newtonsoft, etc.)
        referencedNames.Should().NotContain(name =>
            name.Contains("FluentValidation", StringComparison.OrdinalIgnoreCase));

        // Zero non-Mediator Muonroi dependencies
        referencedNames.Should().NotContain(name =>
            name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase));

        // Strictly bounded to BCL/System + Microsoft.Extensions.DependencyInjection/Logging.Abstractions
        foreach (string name in referencedNames)
        {
            bool allowed = name.Equals("System.Runtime", StringComparison.Ordinal)
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.Equals("netstandard", StringComparison.Ordinal)
                || name.Equals("Microsoft.Extensions.DependencyInjection.Abstractions", StringComparison.Ordinal)
                || name.Equals("Microsoft.Extensions.Logging.Abstractions", StringComparison.Ordinal);

            allowed.Should().BeTrue(
                $"Muonroi.Mediator.Core must remain zero-dependency, but referenced unexpected assembly '{name}'.");
        }
    }

    [Fact]
    public void AddGeneratedMediator_RegistersGeneratedMediatorDispatcher()
    {
        ServiceCollection services = new();
        services.AddGeneratedMediator();

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        IMediatorDispatcher? dispatcher = scope.ServiceProvider.GetService<IMediatorDispatcher>();
        Assert.NotNull(dispatcher);
        dispatcher.GetType().Name.Should().Be("GeneratedMediatorDispatcher");
        dispatcher.GetType().Namespace.Should().Be("Muonroi.Mediator.Generated");

        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        mediator.Should().BeOfType<MMediator>();

        IRequestContextBag bag = scope.ServiceProvider.GetRequiredService<IRequestContextBag>();
        bag.Set("k", 123);
        bag.Contains("k").Should().BeTrue();
        bag.Get<int>("k").Should().Be(123);
    }

    [Fact]
    public async Task GeneratedMediator_Send_WithResponse_DispatchesViaAotDispatcher()
    {
        ExecutionLog log = new();
        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddGeneratedMediator();

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        IMediatorDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IMediatorDispatcher>();
        ServiceFactory factory = scope.ServiceProvider.GetRequiredService<ServiceFactory>();
        bool handled = dispatcher.TrySend(new AotEchoRequest("direct"), factory, CancellationToken.None, out Task<string> directTask);
        handled.Should().BeTrue();
        (await directTask).Should().Be("echo:direct");

        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        string response = await mediator.Send(new AotEchoRequest("aot"));
        response.Should().Be("echo:aot");
        log.Snapshot().Should().Equal("handler:direct", "handler:aot");
    }

    [Fact]
    public async Task GeneratedMediator_Send_VoidRequest_DispatchesViaAotDispatcher()
    {
        ExecutionLog log = new();
        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddGeneratedMediator();

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        await mediator.Send(new AotVoidCommand("cmd-1"));

        log.Snapshot().Should().Equal("void:cmd-1");
    }

    [Fact]
    public async Task GeneratedMediator_Publish_SequentialAndParallel_DispatchesViaAotDispatcher()
    {
        // 1. Sequential
        ExecutionLog seqLog = new();
        ServiceCollection seqServices = new();
        seqServices.AddSingleton(seqLog);
        seqServices.AddGeneratedMediator();

        using (ServiceProvider seqProvider = seqServices.BuildServiceProvider())
        using (IServiceScope seqScope = seqProvider.CreateScope())
        {
            IMediatorDispatcher dispatcher = seqScope.ServiceProvider.GetRequiredService<IMediatorDispatcher>();
            ServiceFactory factory = seqScope.ServiceProvider.GetRequiredService<ServiceFactory>();
            bool handled = dispatcher.TryPublish(
                new AotSequentialNotification("s1"),
                factory,
                MNotificationStrategy.Sequential,
                CancellationToken.None,
                out Task publishTask);
            handled.Should().BeTrue();
            await publishTask;

            // HandlerA must complete before HandlerB starts under Sequential strategy
            seqLog.Snapshot().Should().Equal("seq-a-start:s1", "seq-a-end:s1", "seq-b:s1");
        }

        // 2. ParallelWaitAll (barrier proves both handlers run concurrently)
        ExecutionLog parLog = new();
        ParallelBarrier barrier = new();
        ServiceCollection parServices = new();
        parServices.AddSingleton(parLog);
        parServices.AddSingleton(barrier);
        parServices.AddGeneratedMediator();

        using (ServiceProvider parProvider = parServices.BuildServiceProvider())
        using (IServiceScope parScope = parProvider.CreateScope())
        {
            IMediator mediator = parScope.ServiceProvider.GetRequiredService<IMediator>();
            await mediator.Publish(new AotParallelNotification("p1"));

            parLog.Snapshot().Should().BeEquivalentTo(["par-a:p1", "par-b:p1"]);
        }
    }

    [Fact]
    public async Task GeneratedMediator_CreateStream_YieldsItemsViaAotDispatcher()
    {
        ServiceCollection services = new();
        services.AddGeneratedMediator();

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        IMediatorDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<IMediatorDispatcher>();
        ServiceFactory factory = scope.ServiceProvider.GetRequiredService<ServiceFactory>();
        bool handled = dispatcher.TryCreateStream(
            new AotCountStreamRequest(3),
            factory,
            CancellationToken.None,
            out IAsyncEnumerable<int> directStream);
        handled.Should().BeTrue();

        List<int> directItems = [];
        await foreach (int item in directStream)
        {
            directItems.Add(item);
        }

        directItems.Should().Equal(10, 20, 30);

        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        List<int> mediatedItems = [];
        await foreach (int item in mediator.CreateStream(new AotCountStreamRequest(4)))
        {
            mediatedItems.Add(item);
        }

        mediatedItems.Should().Equal(10, 20, 30, 40);
    }

    [Fact]
    public async Task GeneratedMediator_CustomPipelineBehaviors_ExecuteInOuterToInnerOrder()
    {
        ExecutionLog log = new();
        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddGeneratedMediator();
        services.AddTransient<IPipelineBehavior<AotEchoRequest, string>>(_ => new OrderedTagBehavior<AotEchoRequest, string>(log, "B1"));
        services.AddTransient<IPipelineBehavior<AotEchoRequest, string>>(_ => new OrderedTagBehavior<AotEchoRequest, string>(log, "B2"));

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        string result = await mediator.Send(new AotEchoRequest("ordered"));

        result.Should().Be("echo:ordered");
        log.Snapshot().Should().Equal(
            "B1:before",
            "B2:before",
            "handler:ordered",
            "B2:after",
            "B1:after");
    }

    [Fact]
    public async Task GeneratedMediator_PreProcessor_PostProcessor_And_ExceptionHandler_RunAutomatically()
    {
        // 1. Happy path: PreProcessor -> Handler -> PostProcessor
        ExecutionLog happyLog = new();
        ServiceCollection happyServices = new();
        happyServices.AddSingleton(happyLog);
        happyServices.AddGeneratedMediator();

        using (ServiceProvider provider = happyServices.BuildServiceProvider())
        using (IServiceScope scope = provider.CreateScope())
        {
            IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            string response = await mediator.Send(new AotPipelineRequest("alpha"));

            response.Should().Be("ok:alpha");
            happyLog.Snapshot().Should().Equal("pre:alpha", "handler", "post:ok:alpha");
        }

        // 2. Failure path: PreProcessor -> Handler throws -> ExceptionHandler recovers
        ExecutionLog failLog = new();
        ServiceCollection failServices = new();
        failServices.AddSingleton(failLog);
        failServices.AddGeneratedMediator();

        using (ServiceProvider provider = failServices.BuildServiceProvider())
        using (IServiceScope scope = provider.CreateScope())
        {
            IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            string recovered = await mediator.Send(new AotPipelineRequest("beta", ShouldThrow: true));

            recovered.Should().Be("recovered:beta");
            failLog.Snapshot().Should().Equal("pre:beta", "handler", "ex:boom:beta");
        }
    }

    [Fact]
    public async Task StandaloneAddMediatorCore_WorksWithStandardGuardsAndNoDispatcher()
    {
        ExecutionLog log = new();
        ServiceCollection services = new();
        services.AddSingleton(log);
        services.AddMediatorCore(options =>
        {
            options.Assemblies = [typeof(MediatorCoreAndAotGeneratorTests).Assembly];
            options.DefaultNotificationStrategy = MNotificationStrategy.Sequential;
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IMediator mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        string result = await mediator.Send(new AotEchoRequest("standalone"));
        result.Should().Be("echo:standalone");

        MMediator emptyMediator = new(_ => null);
        await Assert.ThrowsAsync<ArgumentNullException>(() => emptyMediator.Send<string>(null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => emptyMediator.Send(new AotEchoRequest("missing")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => emptyMediator.Send(new object()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => emptyMediator.Publish(new object()));
    }
}
