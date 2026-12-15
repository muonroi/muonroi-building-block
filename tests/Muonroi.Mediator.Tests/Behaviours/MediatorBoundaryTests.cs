namespace Muonroi.Mediator.Tests.Behaviours;

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Muonroi.Logging.Exceptions;

public sealed class MediatorBoundaryTests
{
    private sealed record TestRequest(string Value) : IRequest<string>;

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Records.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    private static (ServiceProvider Provider, Capture Capture) Build()
    {
        var capture = new Capture();
        var accessor = new SystemExecutionContextAccessor();
        accessor.Set(new SystemExecutionContext("tenant-a", "user-a", "alice", "corr-1", null, null, true, [], "tests"));
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.AddSingleton<ISystemExecutionContextAccessor>(accessor);
        return (services.BuildServiceProvider(), capture);
    }

    private static MDiagnosticsBehavior<TestRequest, string> Diagnostics(IServiceProvider provider) => new(
        provider.GetRequiredService<IMLog<MDiagnosticsBehavior<TestRequest, string>>>(),
        null!,
        null!,
        provider.GetRequiredService<ISystemExecutionContextAccessor>(),
        new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

    [Fact]
    public async Task Diagnostics_Finished_ReportsRealElapsed()
    {
        var (provider, capture) = Build();

        await Diagnostics(provider).Handle(new TestRequest("x"), async () =>
        {
            await Task.Delay(60);
            return "ok";
        }, CancellationToken.None);

        string finished = capture.Records.Select(r => r.Message).Single(m => m.Contains("Finished", StringComparison.Ordinal));
        long elapsed = long.Parse(Regex.Match(finished, @"in (\d+)ms").Groups[1].Value);
        elapsed.Should().BeGreaterThanOrEqualTo(50);
    }

    [Fact]
    public async Task Chain_HandlerException_IsLoggedOnce()
    {
        var (provider, capture) = Build();
        var handlerLog = provider.GetRequiredService<IMLog<MediatorBoundaryTests>>();
        var logging = new LoggingBehavior<TestRequest, string>(provider.GetRequiredService<IMLog<LoggingBehavior<TestRequest, string>>>());
        MDiagnosticsBehavior<TestRequest, string> diagnostics = Diagnostics(provider);
        var boom = new InvalidOperationException("boom");

        using (MExceptionLogScope.BeginBoundary())
        {
            Func<Task> act = () => logging.Handle(new TestRequest("x"), () => diagnostics.Handle(new TestRequest("x"), () =>
            {
                handlerLog.Error(boom, "inner");
                throw boom;
            }, CancellationToken.None), CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
            handlerLog.Error(boom, "outer");
        }

        capture.Records.Where(r => r.Exception != null).Select(r => r.Message).Should().Equal("inner");
    }

    [Fact]
    public async Task Diagnostics_SlowCall_WarnsOnce_FromRegisteredMonitor()
    {
        var capture = new Capture();
        var accessor = new SystemExecutionContextAccessor();
        accessor.Set(new SystemExecutionContext("tenant-a", "user-a", "alice", "corr-1", null, null, true, [], "tests"));
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.Configure<MLogBoundaryOptions>(o => o.SlowCallThreshold = TimeSpan.FromMilliseconds(100));
        services.AddSingleton<ISystemExecutionContextAccessor>(accessor);
        using ServiceProvider provider = services.BuildServiceProvider();
        MSlowCallMonitor monitor = provider.GetRequiredService<MSlowCallMonitor>();
        var behavior = new MDiagnosticsBehavior<TestRequest, string>(
            provider.GetRequiredService<IMLog<MDiagnosticsBehavior<TestRequest, string>>>(),
            null!,
            null!,
            accessor,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            slowCalls: monitor);

        await behavior.Handle(new TestRequest("x"), async () =>
        {
            // Default sweep is 1 s: 2.5 s leaves a wide margin under full-solution load.
            await Task.Delay(2500);
            return "ok";
        }, CancellationToken.None);

        capture.Records.Count(r => r.Message.StartsWith("TestRequest still running after", StringComparison.Ordinal)).Should().Be(1);
        capture.Records.Should().Contain(r => r.Message.StartsWith("[MEDIATOR] Finished TestRequest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Diagnostics_Validation_IsWarning()
    {
        var (provider, capture) = Build();

        Func<Task> act = () => Diagnostics(provider).Handle(new TestRequest("x"),
            () => throw new MValidationException([new MValidationError("Name", "required")]), CancellationToken.None);

        await act.Should().ThrowAsync<MValidationException>();
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Warning);
    }
}
