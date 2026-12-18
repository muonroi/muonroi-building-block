using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Muonroi.Core.Abstractions.Exceptions;

namespace Muonroi.Grpc.Tests;

public class GrpcTelemetryAndRateLimiterTests
{
    [Fact]
    public void GrpcTelemetryDescriptor_Exposes_ActivitySource_And_MeterNames()
    {
        GrpcTelemetryDescriptor descriptor = new();

        descriptor.ActivitySourceNames.Should().ContainSingle()
            .Which.Should().Be(GrpcRuntimeTelemetry.ActivitySourceName);
        descriptor.MeterNames.Should().ContainSingle()
            .Which.Should().Be(GrpcRuntimeTelemetry.ActivitySourceName);
    }

    [Fact]
    public void GrpcRuntimeTelemetry_TrackRequest_Records_Requests_Duration_And_Errors()
    {
        long requestCount = 0;
        long errorCount = 0;
        List<double> durations = [];
        List<string?> observedTenants = [];

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == GrpcRuntimeTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == "grpc_requests_total")
            {
                Interlocked.Add(ref requestCount, measurement);
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "tenant.id")
                    {
                        observedTenants.Add(tag.Value?.ToString());
                    }
                }
            }
            else if (instrument.Name == "grpc_errors_total")
            {
                Interlocked.Add(ref errorCount, measurement);
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == "grpc_request_duration_ms")
            {
                durations.Add(measurement);
            }
        });
        listener.Start();

        GrpcRuntimeTelemetry.TrackRequest("/svc/OkMethod", "unary", "OK", "tenant-1", TimeSpan.FromMilliseconds(12));
        GrpcRuntimeTelemetry.TrackRequest("/svc/ErrMethod", "unary", "Internal", null, TimeSpan.FromMilliseconds(25));

        requestCount.Should().Be(2);
        errorCount.Should().Be(1);
        durations.Should().Contain(12d);
        durations.Should().Contain(25d);
        observedTenants.Should().Contain("tenant-1");
        observedTenants.Should().Contain(string.Empty);
    }

    [Fact]
    public void GrpcRateLimiter_Throws_When_Config_Is_Null()
    {
        GrpcRateLimiter limiter = new();

        Action act = () => limiter.TryConsume("k", "t", null!, out _);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void GrpcRateLimiter_Allows_All_When_Disabled()
    {
        GrpcRateLimiter limiter = new();
        GrpcRateLimitConfig config = new()
        {
            Enabled = false,
            RequestsPerMinutePerApiKey = 1,
            RequestsPerMinutePerTenant = 1
        };

        limiter.TryConsume("key-1", "tenant-1", config, out string? scope1).Should().BeTrue();
        scope1.Should().BeNull();
        limiter.TryConsume("key-1", "tenant-1", config, out string? scope2).Should().BeTrue();
        scope2.Should().BeNull();
    }

    [Fact]
    public void GrpcRateLimiter_Enforces_ApiKey_And_Tenant_Limits()
    {
        GrpcRateLimiter limiter = new();
        GrpcRateLimitConfig config = new()
        {
            Enabled = true,
            RequestsPerMinutePerApiKey = 2,
            RequestsPerMinutePerTenant = 3
        };

        limiter.TryConsume("key-a", "tenant-a", config, out string? s1).Should().BeTrue();
        s1.Should().BeNull();
        limiter.TryConsume("key-a", "tenant-a", config, out string? s2).Should().BeTrue();
        s2.Should().BeNull();

        // 3rd call with same apiKey hits api-key limit
        limiter.TryConsume("key-a", "tenant-a", config, out string? s3).Should().BeFalse();
        s3.Should().Be("api-key");

        // Different apiKey on same tenant succeeds for 3rd tenant request
        limiter.TryConsume("key-b", "tenant-a", config, out string? s4).Should().BeTrue();
        s4.Should().BeNull();

        // 4th request on same tenant hits tenant limit
        limiter.TryConsume("key-b", "tenant-a", config, out string? s5).Should().BeFalse();
        s5.Should().Be("tenant");
    }

    [Fact]
    public void GrpcRateLimiter_Ignores_Blank_Keys_And_NonPositive_Limits()
    {
        GrpcRateLimiter limiter = new();
        GrpcRateLimitConfig zeroLimits = new()
        {
            Enabled = true,
            RequestsPerMinutePerApiKey = 0,
            RequestsPerMinutePerTenant = 0
        };

        limiter.TryConsume("key-1", "tenant-1", zeroLimits, out string? s1).Should().BeTrue();
        s1.Should().BeNull();

        GrpcRateLimitConfig positiveLimits = new()
        {
            Enabled = true,
            RequestsPerMinutePerApiKey = 1,
            RequestsPerMinutePerTenant = 1
        };

        limiter.TryConsume("   ", null, positiveLimits, out string? s2).Should().BeTrue();
        s2.Should().BeNull();
        limiter.TryConsume(null, "  ", positiveLimits, out string? s3).Should().BeTrue();
        s3.Should().BeNull();
    }

    [Fact]
    public void GrpcRateLimiter_Resets_Counter_When_Window_Advances()
    {
        GrpcRateLimiter limiter = new();
        GrpcRateLimitConfig config = new()
        {
            Enabled = true,
            RequestsPerMinutePerApiKey = 1,
            RequestsPerMinutePerTenant = 10
        };

        limiter.TryConsume("rollover-key", null, config, out _).Should().BeTrue();
        limiter.TryConsume("rollover-key", null, config, out string? scope).Should().BeFalse();
        scope.Should().Be("api-key");

        // Move internal _windowStart back by 2 minutes to deterministically trigger window rollover.
        FieldInfo countersField = typeof(GrpcRateLimiter).GetField("_apiKeyCounters", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object countersObj = countersField.GetValue(limiter)!;
        Type counterType = typeof(GrpcRateLimiter).GetNestedType("WindowCounter", BindingFlags.NonPublic)!;
        PropertyInfo indexer = countersObj.GetType().GetProperty("Item")!;
        object counter = indexer.GetValue(countersObj, ["rollover-key"])!;
        FieldInfo windowStartField = counterType.GetField("_windowStart", BindingFlags.NonPublic | BindingFlags.Instance)!;
        windowStartField.SetValue(counter, DateTimeOffset.UtcNow.AddMinutes(-2));

        limiter.TryConsume("rollover-key", null, config, out string? afterRolloverScope).Should().BeTrue();
        afterRolloverScope.Should().BeNull();
    }
}
