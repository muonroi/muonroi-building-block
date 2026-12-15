namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Muonroi.Logging.Exceptions;
using Xunit;

public class ExceptionLogScopeTests
{
    [Fact]
    public void Scope_None_AlwaysAllowsReport()
    {
        var ex = new InvalidOperationException("x");

        using (MExceptionReportLease? first = MExceptionLogScope.TryBeginReport(ex))
        {
            Assert.NotNull(first);
            first!.Complete();
        }

        Assert.NotNull(MExceptionLogScope.TryBeginReport(ex));
        Assert.False(MExceptionLogScope.IsReported(ex));
    }

    [Fact]
    public void Scope_SecondReport_IsBlocked_AfterComplete()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();

        using (MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(ex))
        {
            lease!.Complete();
        }

        Assert.True(MExceptionLogScope.IsReported(ex));
        Assert.Null(MExceptionLogScope.TryBeginReport(ex));
    }

    [Fact]
    public void Scope_Reserved_BlocksUntilReleased()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();

        MExceptionReportLease? first = MExceptionLogScope.TryBeginReport(ex);
        Assert.Null(MExceptionLogScope.TryBeginReport(ex));
        first!.Dispose();
    }

    [Fact]
    public void Scope_LeaseDisposedWithoutComplete_IsReportableAgain()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();

        using (MExceptionLogScope.TryBeginReport(ex))
        {
            // The write failed: no Complete().
        }

        Assert.False(MExceptionLogScope.IsReported(ex));
        Assert.NotNull(MExceptionLogScope.TryBeginReport(ex));
    }

    [Fact]
    public void Scope_ChildComplete_PropagatesToBoundary()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();

        using (MExceptionLogScope.BeginOperation())
        {
            using MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(ex);
            lease!.Complete();
        }

        Assert.True(MExceptionLogScope.IsReported(ex));
        Assert.Null(MExceptionLogScope.TryBeginReport(ex));
    }

    [Fact]
    public void Scope_NewBoundary_ResetsReported()
    {
        var ex = new InvalidOperationException("cached failure");
        using (MExceptionLogScope.BeginBoundary())
        {
            using MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(ex);
            lease!.Complete();
        }

        using IDisposable next = MExceptionLogScope.BeginBoundary();
        Assert.False(MExceptionLogScope.IsReported(ex));
        Assert.NotNull(MExceptionLogScope.TryBeginReport(ex));
    }

    [Fact]
    public void Scope_SingleInnerWrapper_IsSameFailure_NewWrapperIsNot()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();
        using (MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(ex))
        {
            lease!.Complete();
        }

        Assert.Null(MExceptionLogScope.TryBeginReport(new AggregateException(ex)));
        Assert.Null(MExceptionLogScope.TryBeginReport(new TargetInvocationException(ex)));
        Assert.NotNull(MExceptionLogScope.TryBeginReport(new InvalidOperationException("wrapped", ex)));
    }

    [Fact]
    public async Task Scope_ConcurrentReports_OnlyOneLeaseWins()
    {
        var ex = new InvalidOperationException("x");
        using IDisposable boundary = MExceptionLogScope.BeginBoundary();
        int winners = 0;
        using var start = new ManualResetEventSlim();

        Task[] tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            using IDisposable operation = MExceptionLogScope.BeginOperation();
            start.Wait();
            using MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(ex);
            if (lease != null)
            {
                Interlocked.Increment(ref winners);
                lease.Complete();
            }
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, winners);
    }

    [Fact]
    public void Scope_CancellationExpected_ReadsBoundaryPredicate()
    {
        bool aborted = false;
        Assert.False(MExceptionLogScope.CancellationExpected);

        using IDisposable boundary = MExceptionLogScope.BeginBoundary(() => aborted);
        using IDisposable operation = MExceptionLogScope.BeginOperation();
        Assert.False(MExceptionLogScope.CancellationExpected);
        aborted = true;
        Assert.True(MExceptionLogScope.CancellationExpected);
    }

    [Fact]
    public void Scope_DisposedOutOfOrder_RestoresLiveAncestor()
    {
        var ex = new InvalidOperationException("x");
        IDisposable boundary = MExceptionLogScope.BeginBoundary();
        IDisposable operation = MExceptionLogScope.BeginOperation();

        boundary.Dispose();
        operation.Dispose();

        Assert.NotNull(MExceptionLogScope.TryBeginReport(ex));
        Assert.False(MExceptionLogScope.IsReported(ex));
    }
}
