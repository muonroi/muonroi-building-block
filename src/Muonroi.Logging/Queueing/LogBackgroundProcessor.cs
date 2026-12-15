namespace Muonroi.Logging.Queueing;

/// <summary>
/// A background service that consumes log events from the in-memory queue and flushes them to the underlying logger providers.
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
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield immediately to avoid blocking the host's StartAsync method
        await Task.Yield();

        // 1. Startup Recovery: Drain orphaned disk buffers from previous crashes
        RecoverOrphanedDiskBuffers();

        // 2. Single ordered reader: records are emitted in call order.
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
            // 3. Graceful shutdown: stop accepting new logs and flush what is left to the sinks,
            //    which are still alive while hosted services stop.
            FlushRemainingToSinks();
        }
    }

    private void RecoverOrphanedDiskBuffers()
    {
        foreach (LogEvent logEvent in _diskBuffer.ReadAndCleanupOrphanedBuffers())
        {
            ProcessLogEvent(logEvent);
            MLogMetrics.RecordReplayed();
            // We do not return these to the pool as they were instantiated by JSON deserializer, not rented.
        }
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        await foreach (LogEvent logEvent in _queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            ProcessLogEvent(logEvent);
            _logEventPool.Return(logEvent);
        }
    }

    private void ProcessLogEvent(LogEvent logEvent)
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
        }
        catch (Exception ex)
        {
            // Sink failed (e.g. invalid format or disconnected provider). Keep the processor alive, but say so.
            MLogSelfDiagnostics.Report("Processor.Write", ex);
            MLogMetrics.RecordDeliveryFailure();
        }
    }

    private void FlushRemainingToSinks()
    {
        // Tell the queue to stop accepting new items
        _queue.Complete();

        // A stop can arrive before the reader loop starts; deliver leftovers in order instead of deferring them to disk.
        foreach (LogEvent logEvent in _queue.Drain())
        {
            ProcessLogEvent(logEvent);
            _logEventPool.Return(logEvent);
        }
    }
}
