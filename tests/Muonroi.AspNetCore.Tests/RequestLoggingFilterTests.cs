namespace Muonroi.AspNetCore.Tests;

public class RequestLoggingFilterTests
{
    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "app";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ListLogger<T> : IMLog<T>, IDisposable
    {
        public readonly List<object?> States = [];
        private bool _disposed;

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return this;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            States.Add(state);
        }

        public IMLogContextScope BeginProperty(string key, object? value)
        {
            return NullLogContextScope.Instance;
        }

        public void Info(string messageTemplate, params object?[] args)
        {
            if (args.Length == 1)
            {
                States.Add(args[0]);
                return;
            }

            States.Add(messageTemplate);
        }

        public void Warn(string messageTemplate, params object?[] args)
        {
            Warnings.Add(messageTemplate + " | " + string.Join(", ", args));
            States.Add(messageTemplate);
        }

        public readonly List<string> Warnings = [];

        public void Error(Exception? ex, string messageTemplate, params object?[] args)
        {
            States.Add(messageTemplate);
        }

        public void Debug(string messageTemplate, params object?[] args)
        {
            States.Add(messageTemplate);
        }

        public void InfoTrace(string messageTemplate, params object?[] args)
        {
            throw new NotImplementedException();
        }
        public void InfoContext(string message, object? request = null, object? result = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }

        private sealed class NullLogContextScope : IMLogContextScope
        {
            public static readonly NullLogContextScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class Exploding
    {
        public string Value => throw new InvalidOperationException("getter failed");
    }

    private sealed class PinDto
    {
        public string UserName { get; set; } = "bob";

        public int Pin { get; set; }

        public int Otp { get; set; }
    }

    [Fact]
    public async Task NumericSensitiveArgument_IsMaskedInLog()
    {
        var capture = new MessageCapture();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.AddSingleton(Substitute.For<ISystemExecutionContextAccessor>());
        using ServiceProvider provider = services.BuildServiceProvider();
        var (filter, context, action) = CreateFilter(
            provider.GetRequiredService<IMLog<RequestLoggingFilter>>(),
            new Dictionary<string, object?> { ["dto"] = new PinDto { Pin = 987654, Otp = 135792 } });

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));

        Assert.Contains(capture.Messages, m => m.Contains("bob", StringComparison.Ordinal));
        Assert.False(capture.Messages.Any(m => m.Contains("987654", StringComparison.Ordinal) || m.Contains("135792", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, capture.Messages));
    }

    private sealed class LoginDto
    {
        public string UserName { get; set; } = "bob";

        public string Password { get; set; } = string.Empty;
    }

    private sealed class MessageCapture : ILoggerProvider
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(MessageCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Messages.Enqueue(formatter(state, exception));
        }
    }

    private static (RequestLoggingFilter Filter, ActionExecutingContext Context, ActionContext Action) CreateFilter(
        IMLog<RequestLoggingFilter>? logger, IDictionary<string, object?> arguments, ILogSanitizer? sanitizer = null)
    {
        RequestLoggingFilter filter = new(
            logger,
            new MJsonSerializeService(),
            new MAuthenticateInfoContext(false),
            new ConfigurationBuilder().Build(),
            new FakeEnvironment(),
            sanitizer);
        ActionContext actionContext = new(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        return (filter, new ActionExecutingContext(actionContext, [], arguments, new object()), actionContext);
    }

    [Fact]
    public async Task RequestLoggingFilter_FailedAction_EntryHasNoStackTrace()
    {
        ListLogger<RequestLoggingFilter> logger = new();
        var (filter, context, action) = CreateFilter(logger, new Dictionary<string, object?>());

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())
        {
            Exception = new Muonroi.Core.Abstractions.Exceptions.MConflictException("dup")
        }));

        MLogEntry completed = Assert.IsType<MLogEntry>(logger.States.Last());
        Assert.Equal("Error", completed.LogType);
        Assert.Equal("CONFLICT", completed.ErrorCode);
        Assert.Null(completed.LogTrace);
    }

    [Fact]
    public async Task Sanitizer_DoesNotMutateActionArguments()
    {
        var arguments = new Dictionary<string, object?> { ["secret"] = "value" };
        var (filter, context, action) = CreateFilter(new ListLogger<RequestLoggingFilter>(), arguments, new DummySanitizer());

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));

        Assert.Equal("value", context.ActionArguments["secret"]);
    }

    [Fact]
    public async Task ArgumentSerializationFailure_IsLogged()
    {
        ListLogger<RequestLoggingFilter> logger = new();
        var (filter, context, action) = CreateFilter(logger, new Dictionary<string, object?> { ["input"] = new Exploding() });

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));

        string warning = Assert.Single(logger.Warnings);
        Assert.Contains("Exploding", warning, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", warning, StringComparison.Ordinal);
        MLogEntry entry = Assert.IsType<MLogEntry>(logger.States.First(s => s is MLogEntry));
        Assert.Contains("Exploding", entry.Data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SensitiveArgument_IsMaskedInLog()
    {
        var capture = new MessageCapture();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.AddSingleton(Substitute.For<ISystemExecutionContextAccessor>());
        using ServiceProvider provider = services.BuildServiceProvider();
        var (filter, context, action) = CreateFilter(
            provider.GetRequiredService<IMLog<RequestLoggingFilter>>(),
            new Dictionary<string, object?> { ["dto"] = new LoginDto { Password = "p@ss" } });

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));

        Assert.NotEmpty(capture.Messages);
        Assert.Contains(capture.Messages, m => m.Contains("bob", StringComparison.Ordinal));
        Assert.False(capture.Messages.Any(m => m.Contains("p@ss", StringComparison.Ordinal)), string.Join(Environment.NewLine, capture.Messages));
    }

    private sealed class ThrowLogger<T> : IMLog<T>
    {
        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            throw new InvalidOperationException("log fail");
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return NullDisposable.Instance;
        }

        public IMLogContextScope BeginProperty(string key, object? value)
        {
            return NullLogContextScope.Instance;
        }

        public void Info(string messageTemplate, params object?[] args)
        {
            throw new InvalidOperationException("log fail");
        }

        public void Warn(string messageTemplate, params object?[] args)
        {
            throw new InvalidOperationException("log fail");
        }

        public void Error(Exception? ex, string messageTemplate, params object?[] args)
        {
            throw new InvalidOperationException("log fail");
        }

        public void Debug(string messageTemplate, params object?[] args)
        {
            throw new InvalidOperationException("log fail");
        }

        public void InfoTrace(string messageTemplate, params object?[] args)
        {
            throw new NotImplementedException();
        }
        public void InfoContext(string message, object? request = null, object? result = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, [System.Runtime.CompilerServices.CallerMemberName] string memberName = "", [System.Runtime.CompilerServices.CallerFilePath] string filePath = "", [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0) { }

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();
            public void Dispose()
            {
            }
        }

        private sealed class NullLogContextScope : IMLogContextScope
        {
            public static readonly NullLogContextScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class DummySanitizer : ILogSanitizer
    {
        public IDictionary<string, object?> Sanitize(IDictionary<string, object?> data)
        {
            data["secret"] = "***";
            return data;
        }
    }

    [Fact]
    public async Task OnActionExecutionAsync_Logs_Request()
    {
        ListLogger<RequestLoggingFilter> logger = new();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SiteCode"] = "s" })
            .Build();

        RequestLoggingFilter filter = new(
            logger,
            new MJsonSerializeService(),
            new MAuthenticateInfoContext(false),
            config,
            new FakeEnvironment(),
            new DummySanitizer());

        DefaultHttpContext context = new();
        ActionContext actionContext = new(context, new RouteData(), new ActionDescriptor());
        ActionExecutingContext executingContext = new(
            actionContext,
            [],
            new Dictionary<string, object?> { ["secret"] = "value" },
            new object());

        bool called = false;
        Task<ActionExecutedContext> Next()
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, [], new object()));
        }

        await filter.OnActionExecutionAsync(executingContext, Next);

        Assert.True(called);
        Assert.Equal(2, logger.States.Count);
        string allLogs = string.Join(" ", logger.States.Select(x => x?.ToString() ?? string.Empty));
        Assert.DoesNotContain("value", allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnActionExecutionAsync_Allows_NullLogger()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        RequestLoggingFilter filter = new(
            null,
            new MJsonSerializeService(),
            new MAuthenticateInfoContext(false),
            config,
            new FakeEnvironment());

        DefaultHttpContext context = new();
        ActionContext actionContext = new(context, new RouteData(), new ActionDescriptor());
        ActionExecutingContext executingContext = new(actionContext, [], new Dictionary<string, object?>(), new object());

        await filter.OnActionExecutionAsync(
            executingContext,
            () => Task.FromResult(new ActionExecutedContext(actionContext, [], new object())));

        Assert.NotNull(executingContext);
    }

    [Fact]
    public async Task OnActionExecutionAsync_Throws_When_Logger_Fails()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        RequestLoggingFilter filter = new(
            new ThrowLogger<RequestLoggingFilter>(),
            new MJsonSerializeService(),
            new MAuthenticateInfoContext(false),
            config,
            new FakeEnvironment());

        DefaultHttpContext context = new();
        ActionContext actionContext = new(context, new RouteData(), new ActionDescriptor());
        ActionExecutingContext executingContext = new(actionContext, [], new Dictionary<string, object?>(), new object());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            filter.OnActionExecutionAsync(
                executingContext,
                () => Task.FromResult(new ActionExecutedContext(actionContext, [], new object()))));
    }

    [Fact]
    public void Constructor_Creates_Instance()
    {
        IMLog<RequestLoggingFilter> logger = Substitute.For<IMLog<RequestLoggingFilter>>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        IHostEnvironment environment = Substitute.For<IHostEnvironment>();

        RequestLoggingFilter filter = new(
            logger,
            json,
            new MAuthenticateInfoContext(false),
            config,
            environment);

        Assert.NotNull(filter);
    }

    [Fact]
    public void Constructor_Allows_Null_Dependencies()
    {
        RequestLoggingFilter filter = new(null!, null!, null!, null!, null!);
        Assert.NotNull(filter);
    }
}
