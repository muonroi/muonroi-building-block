namespace Muonroi.Logging.Tests;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Exceptions;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class ReportExceptionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_Validation_IsWarning_WithOutcomeAndKind(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<ReportExceptionTests>(sp, cap, log =>
            log.ReportException(new MValidationException([new MValidationError("Name", "required")]), "rejected {Order}", "O-1"));

        CapturedLog record = Assert.Single(records);
        Assert.Equal(LogLevel.Warning, record.Level);
        Assert.Equal("failure", record.Scope["event.outcome"]);
        Assert.Equal("expected", record.Scope["failure.kind"]);
        Assert.Equal("VALIDATION_FAILED", record.Scope["error.code"]);
        Assert.Equal("rejected O-1", record.Message);
    }

    [Fact]
    public async Task Report_ClientAbort_IsInformation()
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<ReportExceptionTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary(() => true);
            log.ReportException(new OperationCanceledException(), "aborted");
        });

        CapturedLog record = Assert.Single(records);
        Assert.Equal(LogLevel.Information, record.Level);
        Assert.Equal("unknown", record.Scope["event.outcome"]);
        Assert.Equal("cancelled", record.Scope["failure.kind"]);
    }

    [Fact]
    public async Task Report_Incident_IsError()
    {
        var (sp, cap) = TestLogging.Build(async: false);

        var records = await TestLogging.RunAsync<ReportExceptionTests>(sp, cap, log =>
            log.ReportException(new InvalidOperationException("boom"), "failed"));

        CapturedLog record = Assert.Single(records);
        Assert.Equal(LogLevel.Error, record.Level);
        Assert.Equal("incident", record.Scope["failure.kind"]);
    }

    [Fact]
    public async Task Report_AfterInnerError_IsDeduped()
    {
        var (sp, cap) = TestLogging.Build(async: false);
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<ReportExceptionTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary();
            log.Error(ex, "inner");
            log.ReportException(ex, "outer");
        });

        Assert.Equal("inner", Assert.Single(records).Message);
    }
}
