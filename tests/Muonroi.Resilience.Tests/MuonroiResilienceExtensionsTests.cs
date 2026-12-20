using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Observability.OpenTelemetry;
using Polly.Registry;

namespace Muonroi.Resilience.Tests;

public class MuonroiResilienceExtensionsTests
{
    [Fact]
    public async Task AddMuonroiResilience_ShouldReturnSameServiceCollectionAndRegisterStandardPipeline()
    {
        ServiceCollection services = new();

        IServiceCollection returned = services.AddMuonroiResilience();

        returned.Should().BeSameAs(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        ResiliencePipelineProvider<string> pipelineProvider = provider.GetRequiredService<ResiliencePipelineProvider<string>>();
        ResiliencePipeline pipeline = pipelineProvider.GetPipeline("muonroi-standard");

        int executions = 0;
        string result = await pipeline.ExecuteAsync(_ =>
        {
            executions++;
            return ValueTask.FromResult("ok");
        });

        result.Should().Be("ok");
        executions.Should().Be(1);
    }

    [Fact]
    public async Task AddMuonroiResilience_WithMTransientException_AndLogger_ShouldRetryLogWarningAndRecordMetric()
    {
        Mock<IMLog> loggerMock = new();
        ServiceCollection services = new();
        services.AddSingleton(loggerMock.Object);
        services.AddMuonroiResilience();

        ConcurrentQueue<(long Value, string? ExceptionType)> recordedMetrics = new();
        using MeterListener listener = CreateRetryMetricListener(recordedMetrics);

        await using ServiceProvider provider = services.BuildServiceProvider();
        ResiliencePipeline pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>()
            .GetPipeline("muonroi-standard");

        int executions = 0;
        string result = await pipeline.ExecuteAsync(_ =>
        {
            executions++;
            if (executions == 1)
            {
                return ValueTask.FromException<string>(new MTransientException("transient db error"));
            }

            return ValueTask.FromResult("recovered");
        });

        result.Should().Be("recovered");
        executions.Should().Be(2);
        loggerMock.Verify(
            x => x.Warn(
                "Retrying operation due to {Exception}. Attempt: {Attempt}",
                It.Is<object?[]>(args =>
                    args.Length == 2
                    && Equals(args[0], "transient db error")
                    && Equals(args[1], 0))),
            Times.Once);
        recordedMetrics.Should().Contain(x => x.Value == 1 && x.ExceptionType == nameof(MTransientException));
    }

    [Fact]
    public async Task AddMuonroiResilience_WithHttpRequestException_WithoutLogger_ShouldRetryAndRecordMetric()
    {
        ServiceCollection services = new();
        services.AddMuonroiResilience();

        ConcurrentQueue<(long Value, string? ExceptionType)> recordedMetrics = new();
        using MeterListener listener = CreateRetryMetricListener(recordedMetrics);

        await using ServiceProvider provider = services.BuildServiceProvider();
        ResiliencePipeline pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>()
            .GetPipeline("muonroi-standard");

        int executions = 0;
        string result = await pipeline.ExecuteAsync(_ =>
        {
            executions++;
            if (executions == 1)
            {
                return ValueTask.FromException<string>(new HttpRequestException("upstream unavailable"));
            }

            return ValueTask.FromResult("recovered-http");
        });

        result.Should().Be("recovered-http");
        executions.Should().Be(2);
        recordedMetrics.Should().Contain(x => x.Value == 1 && x.ExceptionType == nameof(HttpRequestException));
    }

    [Fact]
    public async Task AddMuonroiResilience_WithNonTransientException_ShouldNotRetry()
    {
        Mock<IMLog> loggerMock = new();
        ServiceCollection services = new();
        services.AddSingleton(loggerMock.Object);
        services.AddMuonroiResilience();

        await using ServiceProvider provider = services.BuildServiceProvider();
        ResiliencePipeline pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>()
            .GetPipeline("muonroi-standard");

        int executions = 0;
        Func<Task> act = async () => await pipeline.ExecuteAsync(_ =>
        {
            executions++;
            return ValueTask.FromException(new InvalidOperationException("non-transient"));
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("non-transient");
        executions.Should().Be(1);
        loggerMock.Verify(x => x.Warn(It.IsAny<string>(), It.IsAny<object?[]>()), Times.Never);
    }

    [Fact]
    public async Task AddMuonroiResilience_CircuitBreaker_ShouldOpenAfterMinimumThroughputFailures()
    {
        ServiceCollection services = new();
        services.AddMuonroiResilience();

        await using ServiceProvider provider = services.BuildServiceProvider();
        ResiliencePipeline pipeline = provider.GetRequiredService<ResiliencePipelineProvider<string>>()
            .GetPipeline("muonroi-standard");

        for (int i = 0; i < 5; i++)
        {
            Func<Task> failingCall = async () => await pipeline.ExecuteAsync(_ =>
                ValueTask.FromException(new InvalidOperationException("breaker failure")));
            await failingCall.Should().ThrowAsync<InvalidOperationException>();
        }

        int executionsWhenOpen = 0;
        Func<Task> openCall = async () => await pipeline.ExecuteAsync(_ =>
        {
            executionsWhenOpen++;
            return ValueTask.CompletedTask;
        });

        await openCall.Should().ThrowAsync<BrokenCircuitException>();
        executionsWhenOpen.Should().Be(0);
    }

    private static MeterListener CreateRetryMetricListener(
        ConcurrentQueue<(long Value, string? ExceptionType)> recordedMetrics)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == MuonroiMetrics.Meter.Name && instrument.Name == "muonroi.retry.attempts")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            string? exceptionType = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "exception.type")
                {
                    exceptionType = tag.Value?.ToString();
                }
            }

            recordedMetrics.Enqueue((measurement, exceptionType));
        });
        listener.Start();
        return listener;
    }
}
