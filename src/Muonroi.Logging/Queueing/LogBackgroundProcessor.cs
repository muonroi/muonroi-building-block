namespace Muonroi.Logging.Queueing;

/// <summary>
/// A background service that consumes log events from the in-memory queue and flushes them to the underlying logger
/// providers. When the queue is idle it replays records spilled to the disk buffer, one file at a time, so live records
/// always go first; a spool file is deleted only after every record in it was delivered.
/// </summary>
public sealed class LogBackgroundProcessor(
    IMuonroiLogQueue queue,
    DiskBufferStore diskBuffer,
    ILoggerFactory loggerFactory,
    ObjectPool<LogEvent> logEventPool) : BackgroundService
{
    private readonly IMuonroiLogQueue _queue = queue;
    private readonly DiskBufferStore _diskBuffer = diskBuffer;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;
    private readonly ObjectPool<LogEvent> _logEventPool = logEventPool;
    private long _nextReplayAt;

    /// <summary>How long the queue waits for a live record before it looks at the spool again; also the back-off after
    /// a failed replay.</summary>
    internal TimeSpan ReplayIdleInterval { get; set; } = TimeSpan.FromSeconds(2);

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
            if (!next.IsCompleted)
            {
                // The queue is idle: replay one spool file, then look at the queue again.
                if (TryReplayOne())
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
            _ = ProcessLogEvent(logEvent);
            _logEventPool.Return(logEvent);
            next = reader.MoveNextAsync();
        }
    }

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
            return false;
        }

        foreach (LogEvent logEvent in claim.Events)
        {
            // Replayed events come from the deserializer, not the pool: they are not returned to it.
            if (!ProcessLogEvent(logEvent))
            {
                // Keep the file for a later attempt (records before this one may be delivered again: at-least-once).
                _diskBuffer.Release(claim);
                Volatile.Write(ref _nextReplayAt, Environment.TickCount64 + (long)ReplayIdleInterval.TotalMilliseconds);
                return false;
            }

            MLogMetrics.RecordReplayed();
        }

        _diskBuffer.Ack(claim);
        return true;
    }

    /// <summary>Hands one record to the providers. Returns <see langword="false"/> when a provider threw.</summary>
    private bool ProcessLogEvent(LogEvent logEvent)
    {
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

            return true;
        }
        catch (Exception ex)
        {
            // Sink failed (e.g. invalid format or disconnected provider). Keep the processor alive, but say so.
            MLogSelfDiagnostics.Report("Processor.Write", ex);
            MLogMetrics.RecordDeliveryFailure();
            return false;
        }
    }

    private void FlushRemainingToSinks()
    {
        // Tell the queue to stop accepting new items
        _queue.Complete();

        // A stop can arrive before the reader loop starts; deliver leftovers in order instead of deferring them to disk.
        foreach (LogEvent logEvent in _queue.Drain())
        {
            _ = ProcessLogEvent(logEvent);
            _logEventPool.Return(logEvent);
        }
    }
}
