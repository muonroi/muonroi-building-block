namespace Muonroi.Logging.Exceptions;

/// <summary>Options for boundary records.</summary>
public sealed class MLogBoundaryOptions
{
    /// <summary>
    /// A tracked call still running after this long writes one Warning <c>"{Operation} still running after {ElapsedMs}ms"</c>.
    /// Default <see langword="null"/>: off.
    /// </summary>
    public TimeSpan? SlowCallThreshold { get; set; }
}

/// <summary>
/// Detects calls that run longer than <see cref="MLogBoundaryOptions.SlowCallThreshold"/>. One shared timer checks
/// the tracked calls; a call past the threshold writes exactly one Warning, under the caller's captured
/// <see cref="ExecutionContext"/> so the record carries the caller's tenant, correlation and scopes. The call's own
/// completion record is unaffected.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class MSlowCallMonitor : IDisposable
{
    private const int Pending = 0;
    private const int Fired = 1;
    private const int Completed = 2;

    private readonly TimeSpan? _threshold;
    private readonly ConcurrentDictionary<long, Entry> _entries = new();
    private readonly object _timerGate = new();
    private Timer? _timer;
    private long _nextId;

    /// <summary>Creates the monitor.</summary>
    /// <param name="options">The boundary options.</param>
    public MSlowCallMonitor(IOptions<MLogBoundaryOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        TimeSpan? threshold = options.Value.SlowCallThreshold;
        _threshold = threshold is { } value && value > TimeSpan.Zero ? value : null;
    }

    /// <summary>How often tracked calls are checked. Default 1 s (the warning's resolution).</summary>
    internal TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Whether the shared timer has been started.</summary>
    internal bool IsSweeping => Volatile.Read(ref _timer) != null;

    /// <summary>The number of calls currently tracked.</summary>
    internal int TrackedCount => _entries.Count;

    /// <summary>
    /// Tracks one call until the returned handle is disposed. When the threshold is off, nothing is tracked.
    /// </summary>
    /// <param name="operationName">The name written in the warning.</param>
    /// <param name="log">The logger that writes the warning.</param>
    public IDisposable Track(string operationName, IMLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (_threshold == null)
        {
            return NoOpHandle.Instance;
        }

        var entry = new Entry(this, Interlocked.Increment(ref _nextId), operationName, log, ExecutionContext.Capture(), Stopwatch.GetTimestamp());
        _entries[entry.Id] = entry;
        EnsureTimer();
        return entry;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_timerGate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void EnsureTimer()
    {
        if (Volatile.Read(ref _timer) != null)
        {
            return;
        }

        lock (_timerGate)
        {
            if (_timer != null)
            {
                return;
            }

            // The timer must not keep the first caller's ExecutionContext alive.
            using (ExecutionContext.SuppressFlow())
            {
                Volatile.Write(ref _timer, new Timer(static state => (state as MSlowCallMonitor)?.Sweep(), this, SweepInterval, SweepInterval));
            }
        }
    }

    private void Sweep()
    {
        try
        {
            TimeSpan threshold = _threshold ?? TimeSpan.MaxValue;
            foreach (Entry entry in _entries.Values)
            {
                TimeSpan elapsed = Stopwatch.GetElapsedTime(entry.StartedAt);
                if (elapsed >= threshold && Interlocked.CompareExchange(ref entry.State, Fired, Pending) == Pending)
                {
                    entry.Warn(elapsed);
                }
            }
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("SlowCall.Sweep", ex);
        }
    }

    private sealed class Entry(MSlowCallMonitor owner, long id, string operationName, IMLog log, ExecutionContext? context, long startedAt) : IDisposable
    {
        public int State;

        public long Id { get; } = id;

        public long StartedAt { get; } = startedAt;

        public void Warn(TimeSpan elapsed)
        {
            long elapsedMs = (long)elapsed.TotalMilliseconds;
            if (context == null)
            {
                log.Warn("{OperationName} still running after {ElapsedMs}ms", operationName, elapsedMs);
                return;
            }

            ExecutionContext.Run(context, _ => log.Warn("{OperationName} still running after {ElapsedMs}ms", operationName, elapsedMs), null);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref State, Completed);
            owner._entries.TryRemove(Id, out _);
        }
    }

    private sealed class NoOpHandle : IDisposable
    {
        public static readonly NoOpHandle Instance = new();

        public void Dispose()
        {
        }
    }
}
