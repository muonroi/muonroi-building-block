namespace Muonroi.Logging.Tests;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions.Exceptions;
using Muonroi.Logging.Exceptions;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class ExceptionDedupeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Error_SameExceptionTwiceInBoundary_WritesOnce(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<ExceptionDedupeTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary();
            log.Error(ex, "a");
            log.Error(ex, "b");
        });

        Assert.Equal("a", Assert.Single(records).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Error_SameExceptionOutsideBoundary_WritesTwice(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<ExceptionDedupeTests>(sp, cap, log =>
        {
            log.Error(ex, "a");
            log.Error(ex, "b");
        });

        Assert.Equal(2, records.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Error_ILoggerExtension_IsDedupedToo(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);
        var ex = new InvalidOperationException("boom");

        var records = await TestLogging.RunAsync<ExceptionDedupeTests>(sp, cap, log =>
        {
            using IDisposable boundary = MExceptionLogScope.BeginBoundary();
            log.Error(ex, "e");
            ((ILogger)log).LogWarning(new AggregateException(ex), "w");
        });

        Assert.Equal("e", Assert.Single(records).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Error_Record_CarriesErrorCode(bool async)
    {
        var (sp, cap) = TestLogging.Build(async);

        var records = await TestLogging.RunAsync<ExceptionDedupeTests>(sp, cap, log =>
        {
            log.Error(new MConflictException("dup"), "conflict");
            log.Error(new InvalidOperationException("x"), "plain");
            log.Info("no exception");
        });

        Assert.Equal("CONFLICT", Assert.Single(records, r => r.Message == "conflict").Scope["error.code"]);
        Assert.Equal("SYS-UNK-9999", Assert.Single(records, r => r.Message == "plain").Scope["error.code"]);
        Assert.False(Assert.Single(records, r => r.Message == "no exception").Scope.ContainsKey("error.code"));
    }

    [Fact]
    public void Classifier_MException_UsesErrorCode_TransientRetryable()
    {
        var classifier = new DefaultExceptionClassifier();

        Assert.Equal("CONFLICT", classifier.Classify(new MConflictException("dup")).ErrorCode);
        ExceptionClassification transient = classifier.Classify(new MTransientException("db"));
        Assert.Equal("TRANSIENT_ERROR", transient.ErrorCode);
        Assert.True(transient.Retryable);
    }

    [Fact]
    public void Classifier_Cancellation_IsSysCancelled()
    {
        Assert.Equal("SYS-CANCELLED", new DefaultExceptionClassifier().Classify(new TaskCanceledException()).ErrorCode);
    }

    [Fact]
    public void Classifier_UnwrapsAggregate()
    {
        Assert.Equal("CONFLICT", new DefaultExceptionClassifier().Classify(new AggregateException(new MConflictException("dup"))).ErrorCode);
    }
}
