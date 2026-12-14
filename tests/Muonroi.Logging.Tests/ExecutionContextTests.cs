namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Context;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class ExecutionContextTests
{
    [Fact]
    public async Task Sync_Info_CarriesExecutionContext()
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<ExecutionContextTests>(sp, cap, log => log.Info("x {V}", 1));

        CapturedLog record = Assert.Single(records);
        Assert.Equal("TENANT-1", record.Scope["tenant.id"]);
        Assert.Equal("USER-1", record.Scope["user.id"]);
        Assert.Equal("CORR-1", record.Scope["trace.correlation_id"]);
    }

    public static TheoryData<string> Helpers => new()
    {
        "Warn", "Error", "Debug", "InfoTrace", "InfoContext", "ErrorContext", "Audit"
    };

    [Theory]
    [MemberData(nameof(Helpers))]
    public async Task Sync_AllHelpers_CarryExecutionContext(string helper)
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<ExecutionContextTests>(sp, cap, log => Invoke(log, helper));

        CapturedLog record = Assert.Single(records);
        Assert.Equal("TENANT-1", record.Scope["tenant.id"]);
    }

    [Fact]
    public async Task Ambient_SurvivesAwait_AndIsRemovedOnDispose()
    {
        using (MLogAmbientContext.Push(new Dictionary<string, object?> { ["k"] = "v" }))
        {
            await Task.Yield();
            Assert.Equal("v", Snapshot()["k"]);
        }

        Assert.False(Snapshot().ContainsKey("k"));
    }

    [Fact]
    public void Ambient_InnerValueWins()
    {
        using IDisposable outer = MLogAmbientContext.Push(new Dictionary<string, object?> { ["k"] = 1 });
        IDisposable inner = MLogAmbientContext.Push(new Dictionary<string, object?> { ["k"] = 2 });

        Assert.Equal(2, Snapshot()["k"]);

        inner.Dispose();
        Assert.Equal(1, Snapshot()["k"]);
    }

    [Fact]
    public void Ambient_OutOfOrderDispose_RemovesBothProperties()
    {
        IDisposable a = MLogAmbientContext.Push(new Dictionary<string, object?> { ["a"] = 1 });
        IDisposable b = MLogAmbientContext.Push(new Dictionary<string, object?> { ["b"] = 2 });

        a.Dispose();
        Assert.False(Snapshot().ContainsKey("a"));
        Assert.Equal(2, Snapshot()["b"]);

        b.Dispose();
        Assert.Empty(Snapshot());
    }

    [Fact]
    public void Ambient_RepeatedOutOfOrderDispose_DoesNotAccumulate()
    {
        for (int i = 0; i < 1000; i++)
        {
            IDisposable a = MLogAmbientContext.Push(new Dictionary<string, object?> { ["a"] = i });
            IDisposable b = MLogAmbientContext.Push(new Dictionary<string, object?> { ["b"] = i });
            a.Dispose();
            b.Dispose();
        }

        Assert.Empty(Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledLevel_DoesNotReadContextOrSerializePayload(bool async)
    {
        var accessor = new Mock<ISystemExecutionContextAccessor>();
        accessor.Setup(a => a.Get()).Returns(SystemExecutionContext.Empty);
        var payload = new CountingPayload();
        var (sp, cap) = TestLogging.Build(async, after: s =>
        {
            s.AddSingleton(accessor.Object);
            s.Configure<LoggerFilterOptions>(o => o.MinLevel = LogLevel.Warning);
        });

        var records = await TestLogging.RunAsync<ExecutionContextTests>(sp, cap, log =>
        {
            log.Debug("d");
            log.Info("i");
            log.InfoContext("ic", request: payload);
            log.Audit("Approve", "Order", "O-1", extraData: payload);
            ((ILogger)log).LogInformation("x {V}", 1);
        });

        Assert.Empty(records);
        accessor.Verify(a => a.Get(), Times.Never());
        Assert.Equal(0, payload.Reads);
    }

    private sealed class CountingPayload
    {
        public int Reads { get; private set; }

        public string Value
        {
            get
            {
                Reads++;
                return "v";
            }
        }
    }

    private static Dictionary<string, object?> Snapshot()
    {
        var target = new Dictionary<string, object?>();
        MLogAmbientContext.CopyTo(target);
        return target;
    }

    private static void Invoke(IMLog log, string helper)
    {
        switch (helper)
        {
            case "Warn": log.Warn("w"); break;
            case "Error": log.Error(new InvalidOperationException("e"), "e"); break;
            case "Debug": log.Debug("d"); break;
            case "InfoTrace": log.InfoTrace("t"); break;
            case "InfoContext": log.InfoContext("ic"); break;
            case "ErrorContext": log.ErrorContext(new InvalidOperationException("ec"), "ec"); break;
            case "Audit": log.Audit("Approve", "Order", "O-1"); break;
            default: throw new ArgumentOutOfRangeException(nameof(helper));
        }
    }
}
