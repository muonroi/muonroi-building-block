namespace Muonroi.Messaging.MassTransit.Tests;

using System.Collections.Concurrent;
using global::MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.MassTransit.Messaging;

public class MuonroiConsumerBaseTests
{
    public sealed record OrderPlaced(string Id);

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

    private sealed class TestConsumer(
        ISystemExecutionContextAccessor accessor,
        IMLog<OrderPlaced> log,
        Func<IMLog<OrderPlaced>, Task> handle,
        Muonroi.Governance.License.ILicenseGuard? licenseGuard = null)
        : MuonroiConsumerBase<OrderPlaced>(accessor, log, licenseGuard)
    {
        protected override Task HandleAsync(ConsumeContext<OrderPlaced> context, ISystemExecutionContext executionContext, CancellationToken cancellationToken)
            => handle(Log);
    }

    private static async Task<(Capture Capture, Exception? Thrown)> Consume(Func<IMLog<OrderPlaced>, Task> handle, bool cancelled = false)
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
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        services.AddSingleton(accessor);
        using ServiceProvider provider = services.BuildServiceProvider();
        var consumer = new TestConsumer(accessor, provider.GetRequiredService<IMLog<OrderPlaced>>(), handle);
        ConsumeContext<OrderPlaced> context = Substitute.For<ConsumeContext<OrderPlaced>>();
        context.CancellationToken.Returns(new CancellationToken(cancelled));
        context.MessageId.Returns(Guid.NewGuid());

        Exception? thrown = await Record.ExceptionAsync(() => consumer.Consume(context));
        return (capture, thrown);
    }

    [Fact]
    public async Task Consumer_Exception_ReportedOnce_ByPolicy()
    {
        var (capture, thrown) = await Consume(_ => throw new MConflictException("dup"));

        thrown.Should().BeOfType<MConflictException>();
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task Consumer_Cancellation_IsInformation()
    {
        var (capture, thrown) = await Consume(_ => throw new OperationCanceledException(), cancelled: true);

        thrown.Should().BeOfType<OperationCanceledException>();
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public async Task Consumer_InnerLogged_NoSecondRecord()
    {
        var boom = new InvalidOperationException("boom");

        var (capture, _) = await Consume(log =>
        {
            log.Error(boom, "inner");
            throw boom;
        });

        capture.Records.Where(r => r.Exception != null).Select(r => r.Message).Should().Equal("inner");
    }

    [Fact]
    public async Task Consumer_Success_WithLicenseGuard_EnforcesFeatureAndHandlesMessage()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty);
        IMLog<OrderPlaced> log = Substitute.For<IMLog<OrderPlaced>>();
        Muonroi.Governance.License.ILicenseGuard guard = Substitute.For<Muonroi.Governance.License.ILicenseGuard>();

        bool handled = false;
        TestConsumer consumer = new(accessor, log, _ =>
        {
            handled = true;
            return Task.CompletedTask;
        }, guard);

        ConsumeContext<OrderPlaced> context = Substitute.For<ConsumeContext<OrderPlaced>>();
        context.CancellationToken.Returns(CancellationToken.None);
        context.MessageId.Returns(Guid.NewGuid());

        await consumer.Consume(context);

        handled.Should().BeTrue();
        guard.Received(1).EnsureFeature(Muonroi.Governance.License.FreeTierFeatures.Premium.MessageBus);
    }
}
