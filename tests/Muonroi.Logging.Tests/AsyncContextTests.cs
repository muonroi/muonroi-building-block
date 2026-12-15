namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Context;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class AsyncContextTests
{
    [Fact]
    public async Task Async_BeginProperty_IsReplayed()
    {
        var (sp, cap) = TestLogging.Build(async: true);

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log =>
        {
            using (log.BeginProperty("order.id", "O-42"))
            {
                log.Info("plain {V}", 1);
            }
        });

        Assert.Equal("O-42", Assert.Single(records).Scope["order.id"]);
    }

    [Fact]
    public async Task Async_Audit_CarriesEventKind()
    {
        var (sp, cap) = TestLogging.Build(async: true);

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log => log.Audit("Approve", "Order", "O-42"));

        Assert.Equal("audit", Assert.Single(records).Scope["event.kind"]);
    }

    [Fact]
    public async Task Async_Info_CarriesExecutionContext()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        DateTimeOffset before = DateTimeOffset.UtcNow;

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log => log.Info("x {V}", 1));

        DateTimeOffset after = DateTimeOffset.UtcNow;
        CapturedLog record = Assert.Single(records);
        Assert.Equal("TENANT-1", record.Scope["tenant.id"]);
        Assert.Equal("USER-1", record.Scope["user.id"]);
        Assert.Equal("CORR-1", record.Scope["trace.correlation_id"]);
        DateTimeOffset created = DateTimeOffset.Parse(record.Scope["event.created"]!);
        Assert.InRange(created, before, after);
    }

    [Fact]
    public async Task Async_ExternalMelScope_IsReplayed()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        ILogger plain = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Other");

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log =>
        {
            using (plain.BeginScope(new Dictionary<string, object?> { ["RequestId"] = "R1" }))
            {
                log.Info("x");
            }
        });

        Assert.Equal("R1", Assert.Single(records).Scope["RequestId"]);
    }

    [Fact]
    public async Task Async_ActivityIds_AreCaptured()
    {
        var (sp, cap) = TestLogging.Build(async: true);
        using var activity = new Activity("t").Start();

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log => log.Info("x"));

        CapturedLog record = Assert.Single(records);
        Assert.Equal(activity.TraceId.ToString(), record.Scope["trace.id"]);
        Assert.Equal(activity.SpanId.ToString(), record.Scope["span.id"]);
    }

    [Fact]
    public async Task Async_WithoutExternalScopeProvider_StillCarriesAmbientAndExecutionContext()
    {
        // Simulates a host whose ILoggerFactory never calls SetScopeProvider on the capture provider (e.g. Serilog factory).
        var (sp, cap) = TestLogging.Build(async: true, after: s => s.AddSingleton<IInterceptedLogWriter>(p => new InterceptedLogWriter(
            p.GetRequiredService<IMuonroiLogQueue>(),
            p.GetRequiredService<ObjectPool<LogEvent>>(),
            p.GetRequiredService<DiskBufferStore>(),
            new MLogScopeCaptureProvider())));

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log =>
        {
            using (log.BeginProperty("order.id", "O-42"))
            {
                log.Info("x");
            }
        });

        CapturedLog record = Assert.Single(records);
        Assert.Equal("O-42", record.Scope["order.id"]);
        Assert.Equal("TENANT-1", record.Scope["tenant.id"]);
    }

    [Fact]
    public async Task Async_BeginScopeDictionary_WithoutExternalScopeProvider_IsReplayed()
    {
        var (sp, cap) = TestLogging.Build(async: true, after: s => s.AddSingleton<IInterceptedLogWriter>(p => new InterceptedLogWriter(
            p.GetRequiredService<IMuonroiLogQueue>(),
            p.GetRequiredService<ObjectPool<LogEvent>>(),
            p.GetRequiredService<DiskBufferStore>(),
            new MLogScopeCaptureProvider())));

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log =>
        {
            using (log.BeginScope(new Dictionary<string, object?> { ["order.id"] = "O-42" }))
            {
                log.Info("x");
            }
        });

        Assert.Equal("O-42", Assert.Single(records).Scope["order.id"]);
    }

    private static readonly AsyncLocal<string?> CurrentTenant = new();

    [Fact]
    public async Task Async_ParallelCallers_EachRecordKeepsOwnTenant()
    {
        var context = new Mock<ISystemExecutionContext>();
        context.SetupGet(c => c.TenantId).Returns(() => CurrentTenant.Value);
        context.SetupGet(c => c.CorrelationId).Returns("CORR");
        var accessor = new Mock<ISystemExecutionContextAccessor>();
        accessor.Setup(a => a.Get()).Returns(context.Object);
        var (sp, cap) = TestLogging.Build(async: true, after: s => s.AddSingleton(accessor.Object));

        var records = await TestLogging.RunAsync<AsyncContextTests>(sp, cap, log =>
        {
            Task[] callers = Enumerable.Range(0, 100).Select(i => Task.Run(() =>
            {
                CurrentTenant.Value = "T" + i;
                log.Info("m{I}", i);
            })).ToArray();
            Task.WaitAll(callers);
        });

        Assert.Equal(100, records.Count);
        foreach (CapturedLog record in records)
        {
            string index = record.Message.Substring(1);
            Assert.Equal("T" + index, record.Scope["tenant.id"]);
        }
    }
}
