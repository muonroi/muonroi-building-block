namespace Muonroi.Logging.Queueing;

/// <summary>
/// A background service that consumes log events from the in-memory queue and flushes them to the underlying logger
/// providers. When the queue is idle it replays records spilled to the disk buffer, one file at a time, so live records
/// always go first; a spool file is deleted only after every record in it was delivered.
/// When an <see cref="IMLogRequiredSink"/> is registered, "delivered" means written to it (and, for a spool file,
/// durably flushed); the MEL providers then only observe: their failures are counted, never block delivery.
/// </summary>
public sealed class LogBackgroundProcessor(
    IMuonroiLogQueue queue,
    DiskBufferStore diskBuffer,
    ILoggerFactory loggerFactory,
    ObjectPool<LogEvent> logEventPool,
    IMLogRequiredSink? requiredSink = null) : BackgroundService
{
    // Live records are flushed when the queue goes idle or after this many records, whichever comes first.
    private const int FlushEvery = 512;

    private readonly IMuonroiLogQueue _queue = queue;
    private readonly DiskBufferStore _diskBuffer = diskBuffer;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;
    private readonly ObjectPool<LogEvent> _logEventPool = logEventPool;
    private readonly IMLogRequiredSink? _requiredSink = requiredSink;
    private long _nextReplayAt;
    private int _unflushed;
    private bool _unflushedPriority;
    private int _flushed;

    /// <summary>How long the queue waits for a live record before it looks at the spool again; also the back-off after
    /// a failed replay.</summary>
    internal TimeSpan ReplayIdleInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _flushed, 0);
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // When StopAsync runs before ExecuteAsync starts on the thread pool, the runtime may transition the
        // background task straight to Canceled without executing its finally block. Drain once here so no
        // accepted records are stranded in the queue.
        FlushRemainingToSinks();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield immediately to avoid blocking the host's StartAsync method
        await Task.Yield();

        // Claims left by a process that crashed mid-replay go back to the spool.
        _ = _diskBuffer.ReclaimStaleClaims();

        // Single ordered reader: records are emitted in call order.
        try
        {
            await ConsumeAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during graceful shutdown
        }
        finally
        {
            // Graceful shutdown: stop accepting new logs and flush what is left to the sinks,
            // which are still alive while hosted services stop. The spool is left for the next start.
            FlushRemainingToSinks();
        }
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        await using IAsyncEnumerator<LogEvent> reader = _queue.ReadAllAsync(stoppingToken).GetAsyncEnumerator(stoppingToken);
        ValueTask<bool> next = reader.MoveNextAsync();
        while (true)
        {
            // While stopping, only read what is left; the spool stays for the next start.
            if (!next.IsCompleted && !stoppingToken.IsCancellationRequested)
            {
                // The queue is idle: replay one spool file, then look at the queue again. The enumerator's completion
                // lags a publish by a thread-pool hop, so also ask the queue itself whether live records are waiting.
                if (!LiveRecordsWaiting() && TryReplayOne())
                {
                    continue;
                }

                Task<bool> pending = next.AsTask();
                next = new ValueTask<bool>(pending);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                _ = await Task.WhenAny(pending, Task.Delay(ReplayIdleInterval, idle.Token)).ConfigureAwait(false);
                await idle.CancelAsync().ConfigureAwait(false);
                if (!pending.IsCompleted)
                {
                    continue;
                }
            }

            if (!await next.ConfigureAwait(false))
            {
                return;
            }

            LogEvent logEvent = reader.Current;
            bool priority = logEvent.IsPriority || logEvent.Level >= LogLevel.Error;
            if (ProcessLogEvent(logEvent, out bool requiredFailed) && _requiredSink != null)
            {
                _unflushed++;
                _unflushedPriority |= priority;
            }
            else if (requiredFailed && priority)
            {
                SpillForRedelivery(logEvent);
            }

            _logEventPool.Return(logEvent);
            next = reader.MoveNextAsync();

            // One flush per batch: when the queue has nothing ready, or every FlushEvery records.
            if (!next.IsCompleted || _unflushed >= FlushEvery)
            {
                _ = FlushRequired(_unflushedPriority);
            }
        }
    }

    /// <summary>
    /// A live priority record (Error+, audit) the required sink could not take goes to the disk spool, so it is
    /// written once the sink recovers instead of being lost. The MEL observers already saw it and see it again on
    /// replay (at-least-once).
    /// </summary>
    private void SpillForRedelivery(LogEvent logEvent)
    {
        if (_diskBuffer.WriteBatch([logEvent], "redeliver"))
        {
            MLogMetrics.RecordSpilled();
        }
    }

    /// <summary>Whether live records were published (or reserved) but not yet read. Only the built-in queue can tell;
    /// for a custom <see cref="IMuonroiLogQueue"/> the enumerator's completion is the only signal.</summary>
    private bool LiveRecordsWaiting() => _queue is MuonroiLogQueue queue && queue.Pending > 0;

    /// <summary>Replays one spool file. Returns <see langword="true"/> when a file was delivered in full.</summary>
    private bool TryReplayOne()
    {
        if (Environment.TickCount64 < Volatile.Read(ref _nextReplayAt))
        {
            return false;
        }

        SpoolClaim? claim = _diskBuffer.TryClaimNext();
        if (claim == null)
        {
            // Nothing on disk: look again after the idle interval, not on every idle moment.
            Volatile.Write(ref _nextReplayAt, Environment.TickCount64 + (long)ReplayIdleInterval.TotalMilliseconds);
            return false;
        }

        foreach (LogEvent logEvent in claim.Events)
        {
            // Replayed events come from the deserializer, not the pool: they are not returned to it.
            if (!ProcessLogEvent(logEvent))
            {
                // Keep the file for a later attempt (records before this one may be delivered again: at-least-once).
                // A required-sink failure is an outage of the destination, not a bad file: it does not use up the
                // file's replay attempts.
                _diskBuffer.Release(claim, countAttempt: _requiredSink == null);
                Volatile.Write(ref _nextReplayAt, Environment.TickCount64 + (long)ReplayIdleInterval.TotalMilliseconds);
                return false;
            }
        }

        // A spool file is acked only after its records are durably in the required sink (the receipt).
        if (_requiredSink != null && !FlushRequired(durable: true))
        {
            _diskBuffer.Release(claim, countAttempt: false);
            Volatile.Write(ref _nextReplayAt, Environment.TickCount64 + (long)ReplayIdleInterval.TotalMilliseconds);
            return false;
        }

        _diskBuffer.Ack(claim);
        MLogMetrics.RecordReplayed(claim.Events.Count);
        return true;
    }

    /// <summary>Flushes the required sink (fsync when <paramref name="durable"/>). Returns <see langword="false"/> when
    /// the flush failed; the failure is reported and counted as <c>sink=required</c>.</summary>
    private bool FlushRequired(bool durable)
    {
        if (_requiredSink == null)
        {
            return true;
        }

        try
        {
            _requiredSink.Flush(durable);
            _unflushed = 0;
            _unflushedPriority = false;
            return true;
        }
        catch (Exception ex)
        {
            // Keep the batch state: the bytes may still be buffered, and a priority batch must still be fsynced.
            MLogSelfDiagnostics.Report("Processor.Flush", ex);
            MLogMetrics.RecordDeliveryFailure(MLogMetrics.SinkRequired);
            _unflushedPriority |= durable;
            return false;
        }
    }

    /// <summary>
    /// Hands one record to the required sink (when registered) and to the MEL providers. Returns whether it was
    /// delivered: written to the required sink, or, without one, handed to every provider without an exception.
    /// </summary>
    private bool ProcessLogEvent(LogEvent logEvent) => ProcessLogEvent(logEvent, out _);

    private bool ProcessLogEvent(LogEvent logEvent, out bool requiredFailed)
    {
        bool delivered = true;
        requiredFailed = false;
        if (_requiredSink != null)
        {
            try
            {
                _requiredSink.Write(logEvent);
            }
            catch (Exception ex)
            {
                MLogSelfDiagnostics.Report("Processor.RequiredSink", ex);
                MLogMetrics.RecordDeliveryFailure(MLogMetrics.SinkRequired);
                delivered = false;
                requiredFailed = true;
            }
        }

        try
        {
            ILogger logger = _loggerFactory.CreateLogger(string.IsNullOrWhiteSpace(logEvent.CategoryName) ? "Muonroi.Logging" : logEvent.CategoryName);

            // Replay the snapshot taken on the calling thread; ambient scopes do not flow to this thread.
            using IDisposable? scope = logEvent.Scope is { Count: > 0 } ? logger.BeginScope(logEvent.Scope) : null;

            if (logEvent.Exception != null)
            {
                logger.Log(logEvent.Level, logEvent.Exception, logEvent.MessageTemplate, logEvent.Properties);
            }
            else
            {
                logger.Log(logEvent.Level, logEvent.MessageTemplate, logEvent.Properties);
            }

            return delivered;
        }
        catch (Exception ex)
        {
            // Provider failed (e.g. invalid format or disconnected provider). Keep the processor alive, but say so.
            // With a required sink the providers only observe: their failure does not undo the delivery.
            MLogSelfDiagnostics.Report("Processor.Write", ex);
            MLogMetrics.RecordDeliveryFailure(_requiredSink == null ? MLogMetrics.SinkRequired : MLogMetrics.SinkObserver);
            return _requiredSink != null && delivered;
        }
    }

    private void FlushRemainingToSinks()
    {
        if (Interlocked.Exchange(ref _flushed, 1) != 0)
        {
            return;
        }

        // Tell the queue to stop accepting new items
        _queue.Complete();

        // A stop can arrive before the reader loop starts; deliver leftovers in order instead of deferring them to disk.
        foreach (LogEvent logEvent in _queue.Drain())
        {
            if (!ProcessLogEvent(logEvent, out bool requiredFailed) && requiredFailed &&
                (logEvent.IsPriority || logEvent.Level >= LogLevel.Error))
            {
                SpillForRedelivery(logEvent);
            }

            _logEventPool.Return(logEvent);
        }

        // Everything accepted before stop is on disk when StopAsync returns.
        _ = FlushRequired(durable: true);
    }
}
