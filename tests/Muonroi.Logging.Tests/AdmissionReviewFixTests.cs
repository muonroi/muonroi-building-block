namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Exceptions;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class AdmissionReviewFixTests
{
    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("scope ToString failed");
    }

    [Fact]
    public async Task ScopeToStringThrows_ErrorAndAuditStillDelivered_WithPlaceholder()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        ILogger plain = sp.GetRequiredService<ILogger<AdmissionReviewFixTests>>();

        var records = await TestLogging.RunAsync<AdmissionReviewFixTests>(sp, cap, log =>
        {
            using (plain.BeginScope(new ThrowingToString()))
            {
                log.Error(new InvalidOperationException("db down"), "order failed");
                log.Audit("Approve", "Order", "O-42");
            }
        });

        CapturedLog error = Assert.Single(records, r => r.Message == "order failed");
        Assert.Contains("ToString failed", error.Scope["scope"]);
        Assert.Single(records, r => r.Message.StartsWith("Audit:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScopeToStringThrows_InsideBoundary_FailureIsWrittenOnce()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        ILogger plain = sp.GetRequiredService<ILogger<AdmissionReviewFixTests>>();
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<AdmissionReviewFixTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary();
            using (plain.BeginScope(new ThrowingToString()))
            {
                log.Error(ex, "inner");
            }

            log.Error(ex, "boundary (clean scope)");
        });

        Assert.Single(records, r => r.Message is "inner" or "boundary (clean scope)");
    }

    [Fact]
    public void DroppedRecord_DoesNotMarkFailureAsReported()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 1);
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(queue));
        IMLog<AdmissionReviewFixTests> log = sp.GetRequiredService<IMLog<AdmissionReviewFixTests>>();
        var ex = new InvalidOperationException("retry failed");

        using IDisposable boundary = MExceptionLogScope.BeginBoundary();
        log.Info("fills the queue");
        ((ILogger)log).LogWarning(ex, "inner (dropped: queue full)");
        _ = queue.Drain().ToList();
        ((ILogger)log).LogWarning(ex, "boundary");

        Assert.Equal("boundary", Assert.Single(queue.Drain()).MessageTemplate);
    }
}
