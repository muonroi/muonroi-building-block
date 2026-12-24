namespace Muonroi.Logging.Queueing;

/// <summary>
/// Implementation of <see cref="IMuonroiLogQueue"/>: a single FIFO <see cref="Channel{T}"/> (so output keeps
/// call order) with separate capacity counters for priority and normal records.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class MuonroiLogQueue : IMuonroiLogQueue
{
    private readonly Channel<LogEvent> _channel;
    private readonly int _normalCapacity;
    private readonly int _priorityCapacity;
    private int _normalCount;
    private int _priorityCount;
    private long _droppedCount;
    private volatile bool _completed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiLogQueue"/> class.
    /// </summary>
    /// <param name="normalCapacity">Maximum queued normal records.</param>
    /// <param name="priorityCapacity">Maximum queued priority records (error, critical, audit).</param>
    public MuonroiLogQueue(int normalCapacity = 50_000, int priorityCapacity = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(normalCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(priorityCapacity);
        _normalCapacity = normalCapacity;
        _priorityCapacity = priorityCapacity;
        _channel = Channel.CreateUnbounded<LogEvent>(new UnboundedChannelOptions
        {
            SingleReader = true, // LogBackgroundProcessor is the only reader
            SingleWriter = false
        });
        MLogMetrics.Track(this);
    }

    /// <summary>Records currently reserved or waiting in the queue.</summary>
    internal long Pending => Volatile.Read(ref _normalCount) + (long)Volatile.Read(ref _priorityCount);

    /// <inheritdoc />
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <inheritdoc />
    public bool TryEnqueue(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        return TryReserve(logEvent.IsPriority, logEvent.Level) && Publish(logEvent);
    }

    /// <inheritdoc />
    public bool TryReserve(bool isPriority, LogLevel level = LogLevel.None)
    {
        bool completed = _completed;
        if (!completed && Reserve(isPriority))
        {
            return true;
        }

        CountRejected(isPriority, level, completed ? MLogMetrics.Completed : MLogMetrics.QueueFull);
        return false;
    }

    /// <inheritdoc />
    public bool Publish(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (_channel.Writer.TryWrite(logEvent))
        {
            return true;
        }

        // Queue completed (host stopping) after the reservation: give the capacity back and count the drop.
        Release(logEvent.IsPriority);
        CountRejected(logEvent.IsPriority, logEvent.Level, MLogMetrics.Completed);
        return false;
    }

    /// <inheritdoc />
    public void CancelReservation(bool isPriority)
    {
        Release(isPriority);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LogEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (LogEvent logEvent in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Release(logEvent.IsPriority);
            yield return logEvent;
        }
    }

    /// <inheritdoc />
    public IEnumerable<LogEvent> Drain()
    {
        while (_channel.Reader.TryRead(out LogEvent? logEvent))
        {
            Release(logEvent.IsPriority);
            yield return logEvent;
        }
    }

    /// <inheritdoc />
    public void Complete()
    {
        _completed = true;
        _channel.Writer.TryComplete();
    }

    private void CountRejected(bool priority, LogLevel level, string reason)
    {
        // Normal records are dropped here; a rejected priority record is spilled (and counted) by the writer.
        if (!priority)
        {
            Interlocked.Increment(ref _droppedCount);
            MLogMetrics.RecordDropped(level, reason);
        }
    }

    private bool Reserve(bool priority)
    {
        ref int count = ref priority ? ref _priorityCount : ref _normalCount;
        int capacity = priority ? _priorityCapacity : _normalCapacity;
        while (true)
        {
            // Compare-and-swap: a rejected reservation never raises the count, even for a moment.
            int current = Volatile.Read(ref count);
            if (current >= capacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref count, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void Release(bool priority)
    {
        if (priority)
        {
            Interlocked.Decrement(ref _priorityCount);
        }
        else
        {
            Interlocked.Decrement(ref _normalCount);
        }
    }
}
