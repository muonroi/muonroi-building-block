namespace Muonroi.Logging.Tests;

using System;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Exceptions;
using Xunit;

public class ExceptionLogPolicyTests
{
    private static MValidationException Validation() => new([new MValidationError("Name", "required")]);

    [Fact]
    public void Policy_ExpectedCancellation_IsInformation()
    {
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(new OperationCanceledException(), cancellationExpected: true);

        Assert.Equal(new MExceptionLogDecision(LogLevel.Information, "unknown", MExceptionLogKind.Cancelled), decision);
    }

    [Fact]
    public void Policy_TimeoutCancellation_IsIncident()
    {
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(new TaskCanceledException("timeout"), cancellationExpected: false);

        Assert.Equal(LogLevel.Error, decision.Level);
        Assert.Equal(MExceptionLogKind.Incident, decision.Kind);
        Assert.Equal("failure", decision.Outcome);
    }

    public static TheoryData<Exception, LogLevel, MExceptionLogKind> Categories => new()
    {
        { Validation(), LogLevel.Warning, MExceptionLogKind.Expected },
        { new MConflictException("dup"), LogLevel.Warning, MExceptionLogKind.Expected },
        { new MissingTenantContextException("no tenant"), LogLevel.Error, MExceptionLogKind.Classified },
        { new MTransientException("db down"), LogLevel.Error, MExceptionLogKind.Incident }
    };

    [Theory]
    [MemberData(nameof(Categories))]
    public void Policy_MExceptionCategories_MapAsTable(Exception exception, LogLevel level, MExceptionLogKind kind)
    {
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(exception, cancellationExpected: false);

        Assert.Equal(level, decision.Level);
        Assert.Equal(kind, decision.Kind);
        Assert.Equal("failure", decision.Outcome);
    }

    [Fact]
    public void Policy_ValidationExceptionByName_IsExpected()
    {
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(new System.ComponentModel.DataAnnotations.ValidationException("x"), false);

        Assert.Equal(LogLevel.Warning, decision.Level);
        Assert.Equal(MExceptionLogKind.Expected, decision.Kind);
    }

    [Fact]
    public void Policy_IOExceptionOnExpectedCancellation_IsCancelled_OtherwiseIncident()
    {
        Assert.Equal(MExceptionLogKind.Cancelled, MExceptionLogPolicy.Decide(new System.IO.IOException("client reset"), cancellationExpected: true).Kind);
        Assert.Equal(MExceptionLogKind.Incident, MExceptionLogPolicy.Decide(new System.IO.IOException("disk full"), cancellationExpected: false).Kind);
    }

    [Fact]
    public void Policy_UnknownException_IsIncident()
    {
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(new InvalidOperationException("boom"), cancellationExpected: true);

        Assert.Equal(LogLevel.Error, decision.Level);
        Assert.Equal(MExceptionLogKind.Incident, decision.Kind);
    }

    [Fact]
    public void Unwrap_SingleInnerAggregate_ReturnsInner_MultiInnerUnchanged()
    {
        var inner = new InvalidOperationException("inner");
        var multi = new AggregateException(new Exception("a"), new Exception("b"));

        Assert.Same(inner, MExceptionLogPolicy.Unwrap(new AggregateException(new TargetInvocationException(inner))));
        Assert.Same(multi, MExceptionLogPolicy.Unwrap(multi));
        Assert.Equal(LogLevel.Warning, MExceptionLogPolicy.Decide(new AggregateException(Validation()), false).Level);
    }
}
