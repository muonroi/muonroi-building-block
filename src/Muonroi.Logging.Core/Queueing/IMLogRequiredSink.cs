namespace Muonroi.Logging.Queueing;

/// <summary>
/// The destination a record must reach to count as delivered. When one is registered, the background processor writes
/// every record to it first; the MEL providers become observers whose failures are counted but never block delivery.
/// A spool file is acked only after a durable flush of its records.
/// </summary>
public interface IMLogRequiredSink
{
    /// <summary>Writes one record. Throws when it could not be written. The event is pooled and reused after this
    /// call returns: copy what is needed, never keep a reference to it.</summary>
    /// <param name="logEvent">The record.</param>
    void Write(LogEvent logEvent);

    /// <summary>Flushes written records. Throws when the flush failed.</summary>
    /// <param name="durable"><see langword="true"/> to flush to the storage device (fsync) before returning.</param>
    void Flush(bool durable);
}
