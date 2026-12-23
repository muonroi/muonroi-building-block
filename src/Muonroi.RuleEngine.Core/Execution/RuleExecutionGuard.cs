using System.Globalization;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;

namespace Muonroi.RuleEngine.Core.Execution;

/// <summary>
/// Enforces <see cref="RuleExecutionLimits"/> for one orchestrator run:
/// counts rule-evaluation steps, checks fact-bag size, and delivers the
/// timeout through a linked cancellation token plus between-step checks.
/// </summary>
internal sealed class RuleExecutionGuard : IDisposable
{
    private readonly RuleExecutionLimits _limits;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly CancellationTokenSource? _timeoutCts;
    private readonly CancellationToken _callerToken;
    private int _steps;

    public RuleExecutionGuard(RuleExecutionLimits limits, CancellationToken callerToken)
    {
        _limits = limits;
        _callerToken = callerToken;
        if (limits.Timeout is { } timeout)
        {
            _timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            _timeoutCts.CancelAfter(timeout);
            Token = _timeoutCts.Token;
        }
        else
        {
            Token = callerToken;
        }
    }

    /// <summary>Token handed to rules: caller cancellation plus the timeout.</summary>
    public CancellationToken Token { get; }

    /// <summary>
    /// True when the configured timeout has elapsed. The CancelAfter timer
    /// uses the coarse OS tick and can fire a few ms before the stopwatch
    /// passes the limit, so a fired timeout token (without caller
    /// cancellation) also counts as timed out.
    /// </summary>
    public bool TimedOut =>
        _limits.Timeout is { } timeout
        && (_stopwatch.Elapsed > timeout
            || (_timeoutCts is { IsCancellationRequested: true } && !_callerToken.IsCancellationRequested));

    /// <summary>Counts one rule evaluation and enforces step/timeout limits.</summary>
    public void Step()
    {
        _steps++;
        if (_limits.MaxSteps is { } maxSteps && _steps > maxSteps)
        {
            throw new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.MaxSteps,
                maxSteps.ToString(CultureInfo.InvariantCulture),
                _steps.ToString(CultureInfo.InvariantCulture));
        }

        CheckTimeout();
    }

    /// <summary>Enforces the fact-count limit.</summary>
    public void CheckFacts(int factCount)
    {
        if (_limits.MaxFacts is { } maxFacts && factCount > maxFacts)
        {
            throw new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.MaxFacts,
                maxFacts.ToString(CultureInfo.InvariantCulture),
                factCount.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Enforces the wall-clock timeout between steps.</summary>
    public void CheckTimeout()
    {
        if (TimedOut)
        {
            throw new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.Timeout,
                (_limits.Timeout ?? TimeSpan.Zero).ToString(),
                _stopwatch.Elapsed.ToString());
        }
    }

    /// <summary>
    /// Converts a cancellation caused by the timeout (not by the caller)
    /// into a <see cref="RuleExecutionLimitExceededException"/> so callers
    /// can tell "too slow" apart from "I cancelled".
    /// </summary>
    public Exception TranslateCancellation(OperationCanceledException ex, CancellationToken callerToken) =>
        TimedOut && !callerToken.IsCancellationRequested
            ? new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.Timeout,
                (_limits.Timeout ?? TimeSpan.Zero).ToString(),
                _stopwatch.Elapsed.ToString())
            : ex;

    public void Dispose() => _timeoutCts?.Dispose();
}
