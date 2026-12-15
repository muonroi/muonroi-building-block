namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions.Exceptions;
using Muonroi.Logging.Exceptions;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class ExceptionReviewFixTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HigherLevelAfterLowerWrite_IsWritten_LowerAfterHigherIsNot(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<ExceptionReviewFixTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary();
            ((ILogger)log).LogWarning(ex, "attempt failed");
            log.ReportException(ex, "request failed");
            ((ILogger)log).LogWarning(ex, "again");
            log.Error(ex, "same level again");
        });

        Assert.Equal(new[] { "attempt failed", "request failed" }, records.Select(r => r.Message).ToArray());
        Assert.Equal(LogLevel.Error, records[1].Level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingClassifier_StillWrites_AndDoesNotThrow(bool async)
    {
        var (sp, cap) = TestLogging.Build(async, after: s => s.AddSingleton<IExceptionClassifier, ThrowingClassifier>());
        Exception? thrown = null;

        var records = await TestLogging.RunAsync<ExceptionReviewFixTests>(sp, cap, log =>
            thrown = Record.Exception(() => log.Error(new InvalidOperationException("x"), "handler failed")));

        Assert.Null(thrown);
        Assert.Equal("SYS-UNK-9999", Assert.Single(records).Scope["error.code"]);
    }

    [Fact]
    public async Task ThrowingClassifier_ErrorContext_DoesNotThrow()
    {
        var (sp, cap) = TestLogging.Build(async: false, after: s => s.AddSingleton<IExceptionClassifier, ThrowingClassifier>());
        Exception? thrown = null;

        var records = await TestLogging.RunAsync<ExceptionReviewFixTests>(sp, cap, log =>
            thrown = Record.Exception(() => log.ErrorContext(new InvalidOperationException("x"), "context failed")));

        Assert.Null(thrown);
        Assert.Single(records);
    }

    [Fact]
    public void Policy_ServerErrorMException_IsIncident()
    {
        Exception invariant = Record.Exception(() => Muonroi.Core.Abstractions.Guards.MGuard.State(false, "invariant broken"))!;

        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(invariant, cancellationExpected: false);

        Assert.IsAssignableFrom<MException>(invariant);
        Assert.Equal(LogLevel.Error, decision.Level);
        Assert.Equal(MExceptionLogKind.Incident, decision.Kind);
        Assert.Equal(LogLevel.Warning, MExceptionLogPolicy.Decide(new MConflictException("dup"), false).Level);
    }

    [Fact]
    public void Classifier_HttpClientTimeout_IsNetworkCode()
    {
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());

        Assert.Equal("INF-NET-0001", new DefaultExceptionClassifier().Classify(timeout).ErrorCode);
    }

    [Fact]
    public void EmptyBoundary_AllocatesLittle()
    {
        for (int i = 0; i < 100; i++)
        {
            MExceptionLogScope.BeginBoundary().Dispose();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            MExceptionLogScope.BeginBoundary().Dispose();
        }

        long perBoundary = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
        Assert.True(perBoundary < 250, $"{perBoundary} bytes per empty boundary");
    }

    private sealed class ThrowingClassifier : IExceptionClassifier
    {
        public ExceptionClassification Classify(Exception exception) => throw new NotSupportedException("classifier bug");
    }
}
