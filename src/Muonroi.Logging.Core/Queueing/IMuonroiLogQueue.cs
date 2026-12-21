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

    /// <summary>
    /// Reserves capacity for one record before any capture work is done. Returns <see langword="false"/> when the
    /// queue is full or completed; a rejected normal record is counted in <see cref="DroppedCount"/>.
    /// </summary>
    /// <param name="isPriority">Whether the record is a priority record (error, critical, audit).</param>
    /// <param name="level">The record's level, used to tag the drop metric.</param>
    /// <remarks>Default: always reserves, so a queue written before reservations existed keeps working.</remarks>
    bool TryReserve(bool isPriority, LogLevel level = LogLevel.None) => true;

    /// <summary>
    /// Writes a record whose capacity was reserved with <see cref="TryReserve"/>. Returns <see langword="false"/> when
    /// the queue was completed in the meantime; the reservation is then released and the record counted as dropped.
    /// </summary>
    /// <param name="logEvent">The record.</param>
    /// <remarks>Default: <see cref="TryEnqueue"/>.</remarks>
    bool Publish(LogEvent logEvent) => TryEnqueue(logEvent);

    /// <summary>Returns a reservation that will not be published.</summary>
    /// <param name="isPriority">Whether the reservation was a priority one.</param>
    /// <remarks>Default: nothing to give back.</remarks>
    void CancelReservation(bool isPriority)
    {
    }
}
