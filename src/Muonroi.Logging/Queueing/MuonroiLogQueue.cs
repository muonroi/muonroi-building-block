namespace Muonroi.Logging.Queueing;

/// <summary>
/// Implementation of <see cref="IMuonroiLogQueue"/>: a single FIFO <see cref="Channel{T}"/> (so output keeps
/// call order) with separate capacity counters for priority and normal records.
/// </summary>
public sealed class MuonroiLogQueue : IMuonroiLogQueue
{
    private readonly Channel<LogEvent> _channel;
    private readonly int _normalCapacity;
    private readonly int _priorityCapacity;
    private int _normalCount;
    private int _priorityCount;
    private long _droppedCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiLogQueue"/> class.
    /// </summary>
    /// <param name="normalCapacity">Maximum queued normal records.</param>
    /// <param name="priorityCapacity">Maximum queued priority records (error, critical, audit).</param>
    public MuonroiLogQueue(int normalCapacity = 50_000, int priorityCapacity = 10_000)
    {
        _normalCapacity = MGuard.InRange(normalCapacity, 0, int.MaxValue);
        _priorityCapacity = MGuard.InRange(priorityCapacity, 0, int.MaxValue);
        _channel = Channel.CreateUnbounded<LogEvent>(new UnboundedChannelOptions
        {
            SingleReader = true, // LogBackgroundProcessor is the only reader
            SingleWriter = false
        });
    }

    /// <inheritdoc />
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <inheritdoc />
    public bool TryEnqueue(LogEvent logEvent)
    {
        MGuard.NotNull(logEvent);
        bool priority = logEvent.IsPriority;
        if (!Reserve(priority))
        {
            if (!priority)
            {
                Interlocked.Increment(ref _droppedCount);
            }

            return false;
        }

        if (_channel.Writer.TryWrite(logEvent))
        {
            return true;
        }

        // Queue completed (host stopping): a rejected normal record is dropped, so count it.
        Release(priority);
        if (!priority)
        {
            Interlocked.Increment(ref _droppedCount);
        }

        return false;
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
        _channel.Writer.TryComplete();
    }

    private bool Reserve(bool priority)
    {
        ref int count = ref priority ? ref _priorityCount : ref _normalCount;
        int capacity = priority ? _priorityCapacity : _normalCapacity;
        if (Interlocked.Increment(ref count) <= capacity)
        {
            return true;
        }

        Interlocked.Decrement(ref count);
        return false;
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
