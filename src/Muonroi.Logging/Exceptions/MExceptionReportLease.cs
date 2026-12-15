namespace Muonroi.Logging.Exceptions;

/// <summary>
/// A reservation to write one failure. Call <see cref="Complete"/> after the write; disposing without it releases the
/// reservation so another layer can still write the failure.
/// </summary>
public sealed class MExceptionReportLease : IDisposable
{
    internal static readonly MExceptionReportLease Unscoped = new(null, null, LogLevel.None);

    private readonly MExceptionLogScope.Root? _root;
    private readonly Exception? _key;
    private readonly LogLevel _level;
    private bool _completed;
    private bool _disposed;

    internal MExceptionReportLease(MExceptionLogScope.Root? root, Exception? key, LogLevel level)
    {
        _root = root;
        _key = key;
        _level = level;
    }

    /// <summary>Marks the failure as written for the whole boundary.</summary>
    public void Complete()
    {
        if (_root != null && _key != null && !_disposed)
        {
            _root.Complete(_key, _level);
            _completed = true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_completed && _root != null && _key != null)
        {
            _root.Release(_key);
        }
    }
}
