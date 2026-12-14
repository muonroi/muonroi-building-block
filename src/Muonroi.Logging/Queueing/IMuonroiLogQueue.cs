namespace Muonroi.Logging.Queueing;

/// <summary>
/// An ordered, asynchronous log queue that decouples log production from I/O processing.
/// Records leave the queue in the order they were enqueued; capacity is tracked separately for
/// priority records (<c>LogEvent.IsPriority</c>) and normal records.
/// </summary>
public interface IMuonroiLogQueue
{
    /// <summary>
    /// Enqueues a log event, counting it against the priority or normal capacity.
    /// Returns false if that capacity is exhausted or the queue is closed.
    /// </summary>
    /// <param name="logEvent">The event to enqueue.</param>
    bool TryEnqueue(LogEvent logEvent);

    /// <summary>
    /// Reads events in enqueue order until the queue is completed or <paramref name="cancellationToken"/> fires.
    /// Each yielded event releases its capacity.
    /// </summary>
    /// <param name="cancellationToken">Stops the enumeration.</param>
    IAsyncEnumerable<LogEvent> ReadAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronously removes every event currently in the queue, in enqueue order (used on shutdown).
    /// </summary>
    IEnumerable<LogEvent> Drain();

    /// <summary>
    /// Marks the queue as complete; further enqueue attempts return false.
    /// </summary>
    void Complete();

    /// <summary>
    /// Gets the number of normal (non-priority) events rejected because the normal capacity was exhausted
    /// or the queue was already completed.
    /// </summary>
    long DroppedCount { get; }
}
