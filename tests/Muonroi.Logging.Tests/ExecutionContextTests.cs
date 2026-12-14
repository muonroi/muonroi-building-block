namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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
