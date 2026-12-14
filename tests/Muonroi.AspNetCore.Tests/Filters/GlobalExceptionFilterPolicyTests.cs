namespace Muonroi.AspNetCore.Tests.Filters;

using System.Collections.Concurrent;
using Muonroi.Core.Abstractions.Exceptions;

public class GlobalExceptionFilterPolicyTests
{
    internal sealed class LevelCapture : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(LevelCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Records.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }

    internal static (ServiceProvider Provider, LevelCapture Capture) BuildLogging()
    {
        var capture = new LevelCapture();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.AddSingleton(Substitute.For<ISystemExecutionContextAccessor>());
        return (services.BuildServiceProvider(), capture);
    }

    private static (ProblemDetails Details, ExceptionContext Context, LevelCapture Capture) Run(Exception exception, string environment = "Production")
    {
        (ServiceProvider provider, LevelCapture capture) = BuildLogging();
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(environment);
        var filter = new GlobalExceptionFilter(provider.GetRequiredService<IMLog<GlobalExceptionFilter>>(), env);
        var context = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), []) { Exception = exception };

        filter.OnException(context);

        var result = (ObjectResult)context.Result!;
        return ((ProblemDetails)result.Value!, context, capture);
    }

    [Fact]
    public void Filter_MValidation_Returns400WithErrors()
    {
        var (details, context, capture) = Run(new MValidationException([new MValidationError("Name", "required")]));

        details.Status.Should().Be(400);
        ((ObjectResult)context.Result!).StatusCode.Should().Be(400);
        details.Extensions["errorCode"].Should().Be("VALIDATION_FAILED");
        var errors = details.Extensions["errors"].Should().BeAssignableTo<IEnumerable<MErrorDetail>>().Subject;
        errors.Should().ContainSingle(e => e.Field == "Name");
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Warning);
        context.ExceptionHandled.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Filter_ClientAbort_Is499_Information(bool asIOException)
    {
        (ServiceProvider provider, LevelCapture capture) = BuildLogging();
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns("Production");
        var filter = new GlobalExceptionFilter(provider.GetRequiredService<IMLog<GlobalExceptionFilter>>(), env);
        var cts = new CancellationTokenSource();
        cts.Cancel();
        var http = new DefaultHttpContext { RequestAborted = cts.Token };
        Exception abort = asIOException ? new IOException("The client reset the request stream.") : new OperationCanceledException(cts.Token);
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []) { Exception = abort };

        using (Muonroi.Logging.Exceptions.MExceptionLogScope.BeginBoundary(() => http.RequestAborted.IsCancellationRequested))
        {
            filter.OnException(context);
        }

        context.ExceptionHandled.Should().BeTrue();
        context.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(499);
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public void Filter_MConflict_Returns409()
    {
        var (details, context, _) = Run(new MConflictException("dup"));

        details.Status.Should().Be(409);
        ((ObjectResult)context.Result!).StatusCode.Should().Be(409);
        details.Extensions["errorCode"].Should().Be("CONFLICT");
    }

    [Fact]
    public void Filter_PlainException_Still500_AtError()
    {
        var (details, _, capture) = Run(new InvalidOperationException("secret detail"));

        details.Status.Should().Be(500);
        details.Detail.Should().Be("An unexpected error occurred");
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Error);
    }
}
