namespace Muonroi.Logging;

/// <summary>
/// Default implementation of <see cref="IInterceptedLogWriter"/> that delegates to the underlying logger or background queue.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class InterceptedLogWriter(
    IMuonroiLogQueue? queue = null,
    ObjectPool<LogEvent>? logEventPool = null,
    DiskBufferStore? diskBufferStore = null,
    MLogScopeCaptureProvider? scopeCapture = null,
    MLogMasker? masker = null,
    MLogPayloadSerializer? serializer = null) : IInterceptedLogWriter
{
    private readonly MLogMasker _masker = masker ?? new MLogMasker(new MLogMaskingOptions());
    private readonly MLogPayloadSerializer _serializer = serializer ?? new MLogPayloadSerializer(new MLogPayloadOptions(), masker ?? new MLogMasker(new MLogMaskingOptions()));
    private readonly MLogScopeCaptureProvider? _scopeCapture = scopeCapture;
    private readonly IMuonroiLogQueue? _queue = queue;
    private readonly ObjectPool<LogEvent>? _logEventPool = logEventPool;
    private readonly DiskBufferStore? _diskBufferStore = diskBufferStore;

    /// <inheritdoc />
    public void Write(string categoryName, LogLevel level, ILogger logger, string messageTemplate, params object?[] properties)
    {
        _ = TryWrite(categoryName, level, logger, null, messageTemplate, properties);
    }

    /// <inheritdoc />
    public void Write(string categoryName, LogLevel level, ILogger logger, Exception exception, string messageTemplate, params object?[] properties)
    {
        _ = TryWrite(categoryName, level, logger, exception, messageTemplate, properties);
    }

    /// <summary>
    /// Writes the record and says whether it was kept: written (sync), queued, or spilled to disk. Returns
    /// <see langword="false"/> when the record was filtered out or dropped, so a caller can avoid marking a failure as
    /// written (one owner per failure) when nothing was written.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool TryWrite(string categoryName, LogLevel level, ILogger logger, Exception? exception, string messageTemplate, object?[] properties)
    {
        if (!logger.IsEnabled(level))
        {
            return false;
        }

        if (_queue == null || _logEventPool == null)
        {
            // Sync mode: mask and detach on the calling thread, then hand the record to the providers.
            object?[] detached = MLogDetach.Args(messageTemplate, properties, _masker, _serializer);
            string template = _masker.MaskTemplate(messageTemplate);
            if (exception != null)
            {
                logger.Log(level, exception, template, detached);
            }
            else
            {
                logger.Log(level, template, detached);
            }

            return true;
        }

        // Admission before cost: decide priority and reserve capacity before any masking, serialization or scope
        // capture. Audit is read from the Muonroi ambient store (Audit pushes event.kind there).
        bool isPriority = level >= LogLevel.Error || IsAmbientAudit();
        if (!_queue.TryReserve(isPriority, level))
        {
            // A normal record is dropped (counted by the queue) without paying for capture.
            // A priority record must not be lost: capture it and spill it to disk.
            if (!isPriority)
            {
                return false;
            }

            LogEvent? spilled = TryCapture(categoryName, level, exception, messageTemplate, properties, isPriority);
            if (spilled == null)
            {
                return false;
            }

            bool kept = Spill(spilled);
            _logEventPool.Return(spilled);
            return kept;
        }

        LogEvent? logEvent = TryCapture(categoryName, level, exception, messageTemplate, properties, isPriority);
        if (logEvent == null)
        {
            _queue.CancelReservation(isPriority);
            return false;
        }

        if (_queue.Publish(logEvent))
        {
            return true;
        }

        // The queue completed between reservation and publish (host stopping).
        bool spilledOnStop = isPriority && Spill(logEvent);
        _logEventPool.Return(logEvent);
        return spilledOnStop;
    }

    /// <summary>
    /// Masks, detaches and snapshots the record on the calling thread. Returns <see langword="null"/> (after reporting)
    /// when capture fails, so a broken scope or argument never turns a log call into a throw.
    /// </summary>
    private LogEvent? TryCapture(string categoryName, LogLevel level, Exception? exception, string messageTemplate, object?[] properties, bool isPriority)
    {
        ObjectPool<LogEvent> pool = _logEventPool
            ?? throw new InvalidOperationException("LogEvent ObjectPool must be configured when async queueing is enabled.");
        LogEvent logEvent = pool.Get();
        try
        {
            logEvent.CategoryName = categoryName;
            logEvent.Level = level;
            logEvent.Exception = exception;
            logEvent.MessageTemplate = _masker.MaskTemplate(messageTemplate);
            logEvent.Timestamp = DateTimeOffset.UtcNow;
            logEvent.Properties = MLogDetach.Args(messageTemplate, properties, _masker, _serializer);
            // Snapshot on the calling thread: the background processor cannot read AsyncLocal scopes.
            logEvent.Scope = MLogDetach.Scope(LogScopeSnapshot.Capture(_scopeCapture, logEvent.Timestamp), _masker, _serializer);
            logEvent.IsPriority = isPriority;
            return logEvent;
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("Writer.Capture", ex);
            MLogMetrics.RecordDropped(level, MLogMetrics.CaptureFailed);
            pool.Return(logEvent);
            return null;
        }
    }

    private bool Spill(LogEvent logEvent)
    {
        if (_diskBufferStore == null)
        {
            MLogMetrics.RecordDropped(logEvent.Level, MLogMetrics.SpoolUnavailable);
            return false;
        }

        // WriteBatch never throws: past the cap or on an IO failure it reports and counts the drop itself.
        if (!_diskBufferStore.WriteBatch([logEvent], "fallback_priority"))
        {
            return false;
        }

        MLogMetrics.RecordSpilled();
        return true;
    }

    private static bool IsAmbientAudit()
    {
        return MLogAmbientContext.TryGetValue(LogPropertyConventions.EventKind, out object? kind) && kind is "audit";
    }
}
