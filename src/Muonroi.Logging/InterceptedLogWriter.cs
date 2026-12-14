namespace Muonroi.Logging;

/// <summary>
/// Default implementation of <see cref="IInterceptedLogWriter"/> that delegates to the underlying logger or background queue.
/// </summary>
public sealed class InterceptedLogWriter(
    IMuonroiLogQueue? queue = null,
    ObjectPool<LogEvent>? logEventPool = null,
    DiskBufferStore? diskBufferStore = null,
    MLogScopeCaptureProvider? scopeCapture = null) : IInterceptedLogWriter
{
    private readonly MLogScopeCaptureProvider? _scopeCapture = scopeCapture;
    private readonly IMuonroiLogQueue? _queue = queue;
    private readonly ObjectPool<LogEvent>? _logEventPool = logEventPool;
    private readonly DiskBufferStore? _diskBufferStore = diskBufferStore;

    /// <inheritdoc />
    public void Write(string categoryName, LogLevel level, ILogger logger, string messageTemplate, params object?[] properties)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        if (_queue == null || _logEventPool == null)
        {
            logger.Log(level, messageTemplate, properties);
            return;
        }

        Enqueue(categoryName, level, null, messageTemplate, properties);
    }

    /// <inheritdoc />
    public void Write(string categoryName, LogLevel level, ILogger logger, Exception exception, string messageTemplate, params object?[] properties)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        if (_queue == null || _logEventPool == null)
        {
            logger.Log(level, exception, messageTemplate, properties);
            return;
        }

        Enqueue(categoryName, level, exception, messageTemplate, properties);
    }

    private void Enqueue(string categoryName, LogLevel level, Exception? exception, string messageTemplate, object?[] properties)
    {
        LogEvent logEvent = MGuard.NotNull(_logEventPool).Get();
        logEvent.CategoryName = categoryName;
        logEvent.Level = level;
        logEvent.Exception = exception;
        logEvent.MessageTemplate = messageTemplate;
        logEvent.Timestamp = DateTimeOffset.UtcNow;
        logEvent.Properties = properties;
        // Snapshot on the calling thread: the background processor cannot read AsyncLocal scopes.
        logEvent.Scope = LogScopeSnapshot.Capture(_scopeCapture, logEvent.Timestamp);
        logEvent.IsPriority = level >= LogLevel.Error || IsAudit(logEvent.Scope);

        if (MGuard.NotNull(_queue).TryEnqueue(logEvent))
        {
            return;
        }

        // Normal records rejected by a full queue are dropped and counted by the queue (no disk spam).
        // Priority records must not be lost: spill them to disk synchronously.
        if (logEvent.IsPriority && _diskBufferStore != null)
        {
            try
            {
                _diskBufferStore.WriteBatch([logEvent], "fallback_priority");
            }
            catch (Exception ex)
            {
                // Last resort: the record is lost, but the caller must not crash.
                MLogSelfDiagnostics.Report("Writer.Spill", ex);
            }
        }

        MGuard.NotNull(_logEventPool).Return(logEvent);
    }

    private static bool IsAudit(IReadOnlyDictionary<string, object?> scope)
    {
        return scope.TryGetValue(LogPropertyConventions.EventKind, out object? kind) && kind is "audit";
    }
}
