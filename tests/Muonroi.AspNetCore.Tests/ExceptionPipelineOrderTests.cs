namespace Muonroi.AspNetCore.Tests;

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Muonroi.AspNetCore.Extensions;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Models.Common;
using Muonroi.Quota.Abstractions;

public class ExceptionPipelineOrderTests
{
    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, Exception? Exception)> Records { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Records.Enqueue((category, logLevel, exception));
        }
    }

    private static (ServiceProvider Provider, Capture Capture) Build()
    {
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(capture);
            b.SetMinimumLevel(LogLevel.Trace);
            Muonroi.Logging.MLogServiceCollectionExtensions.AddMuonroiLogging(b, useAsyncQueue: false);
        });
        services.AddOptions();
        services.Configure<Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs>(o => o.Enabled = false);
        services.AddMetrics();
        services.AddSingleton(new DiagnosticListener("tests"));
        services.AddSingleton(Substitute.For<ISystemExecutionContextAccessor>());
        services.AddSingleton(Substitute.For<ITenantQuotaTracker>());
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(new LicenseConfigs());
        services.AddSingleton(new MTokenInfo());
        services.AddSingleton<IMJsonSerializeService>(new MJsonSerializeService());
        services.AddSingleton(new MAuthenticateInfoContext(false));
        services.AddSingleton(Substitute.For<Muonroi.Tenancy.Abstractions.ITenantContext>());
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns("Production");
        services.AddSingleton(env);
        return (services.BuildServiceProvider(), capture);
    }

    private static async Task<DefaultHttpContext> Send(RequestDelegate pipeline, IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await pipeline(context);
        return context;
    }

    [Fact]
    public async Task Pipeline_EndpointException_IsHandledByMuonroiMiddleware_Once_AtPolicyLevel()
    {
        var (provider, capture) = Build();
        var app = new ApplicationBuilder(provider);
        app.UseDefaultMiddleware();
        app.UseMuonroiExceptionHandler(); // what ConfigureEndpoints does after UseDefaultMiddleware
        app.Run(_ => throw new MValidationException([new MValidationError("Name", "required")]));

        DefaultHttpContext context = await Send(app.Build(), provider);

        context.Response.StatusCode.Should().Be(400);
        var record = capture.Records.Should().ContainSingle(r => r.Exception != null).Subject;
        record.Level.Should().Be(LogLevel.Warning);
        record.Category.Should().Contain("MExceptionMiddleware");
    }

    [Fact]
    public async Task Pipeline_WithoutDefaultMiddleware_HandlerStillMapsMException()
    {
        var (provider, _) = Build();
        var app = new ApplicationBuilder(provider);
        app.UseMuonroiExceptionHandler();
        app.Run(_ => throw new MConflictException("dup"));

        DefaultHttpContext context = await Send(app.Build(), provider);

        context.Response.StatusCode.Should().Be(409);
    }

    [Theory]
    [InlineData(typeof(KeyNotFoundException), 404)]
    [InlineData(typeof(UnauthorizedAccessException), 401)]
    [InlineData(typeof(ArgumentException), 400)]
    [InlineData(typeof(InvalidOperationException), 500)]
    public async Task Pipeline_EndpointBclException_KeepsStatusMapping(Type exceptionType, int status)
    {
        var (provider, _) = Build();
        var app = new ApplicationBuilder(provider);
        app.UseDefaultMiddleware();
        app.UseMuonroiExceptionHandler();
        app.Run(_ => throw (Exception)Activator.CreateInstance(exceptionType, "x")!);

        DefaultHttpContext context = await Send(app.Build(), provider);

        context.Response.StatusCode.Should().Be(status);
    }
}
