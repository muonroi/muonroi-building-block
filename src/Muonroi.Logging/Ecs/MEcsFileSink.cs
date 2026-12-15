using System.Runtime.ExceptionServices;

namespace Muonroi.Logging.Ecs;

/// <summary>
/// Writes records as ECS NDJSON (one <see cref="MEcsDocumentWriter"/> document per line) to rotating files, for a log
/// shipper (Filebeat/Elastic Agent, Grafana Alloy/Promtail) to read. Each rotation starts a new file and never renames
/// one; files are opened with read/delete sharing so a shipper can follow and remove them. Message templates and scopes
/// are resolved by MEL itself (a private logger factory), so the document matches the <c>muonroi-ecs</c> console output.
/// </summary>
public sealed class MEcsFileSink : IMLogRequiredSink, IDisposable
{
    private const int StreamBufferBytes = 64 * 1024;

    private readonly MEcsFileOptions _options;
    private readonly MEcsDocumentWriter _writer;
    private readonly ILoggerFactory _factory;
    private readonly ArrayBufferWriter<byte> _line = new(1024);
    private readonly object _lock = new();
    private Utf8JsonWriter? _json;
    private FileStream? _stream;
    private long _currentBytes;
    private int _sequence;
    private long _durableFlushes;
    private DateTimeOffset _recordTimestamp;
    private bool _disposed;

    /// <summary>Creates the sink. No file is touched until the first <see cref="Write"/>.</summary>
    /// <param name="options">The file options and service identity.</param>
    /// <param name="masker">The masker used for messages, exception text and values.</param>
    public MEcsFileSink(MEcsFileOptions options, MLogMasker masker)
    {
        _options = MGuard.NotNull(options);
        _writer = new MEcsDocumentWriter(options, MGuard.NotNull(masker));
        _factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new MEcsFileLoggerProvider(this)));
    }

    /// <summary>The number of durable (fsync) flushes so far.</summary>
    internal long DurableFlushCount => Interlocked.Read(ref _durableFlushes);

    /// <inheritdoc />
    public void Write(LogEvent logEvent)
    {
        MGuard.NotNull(logEvent);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _line.Clear();
            _recordTimestamp = logEvent.Timestamp == default ? DateTimeOffset.UtcNow : logEvent.Timestamp;
            ILogger logger = _factory.CreateLogger(string.IsNullOrWhiteSpace(logEvent.CategoryName) ? "Muonroi.Logging" : logEvent.CategoryName);
            try
            {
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
            catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
            {
                // MEL wraps a provider exception; surface the real one to the caller (the receipt failure).
                ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
            }

            if (_line.WrittenCount == 0)
            {
                return;
            }

            Append(_line.WrittenSpan);
        }
    }

    /// <inheritdoc />
    public void Flush(bool durable)
    {
        lock (_lock)
        {
            if (_stream == null)
            {
                return;
            }

            _stream.Flush(flushToDisk: durable);
            if (durable)
            {
                Interlocked.Increment(ref _durableFlushes);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                CloseCurrent(durable: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                MLogSelfDiagnostics.Report("EcsFile.Dispose", ex);
            }

            _json?.Dispose();
            _factory.Dispose();
        }
    }

    // Called by the private provider on the writing thread, inside Write's lock.
    private void Capture<TState>(LogLevel level, string category, TState state, Exception? exception, Func<TState, Exception?, string> formatter, IExternalScopeProvider? scopes)
    {
        MEcsLogRecord record = MEcsMelRecord.Create(_recordTimestamp, level, category, state, exception, formatter, scopes);
        if (_json == null)
        {
            _json = new Utf8JsonWriter(_line, MEcsDocumentWriter.JsonOptions);
        }
        else
        {
            _json.Reset(_line);
        }

        _writer.Write(record, _json);
        _json.Flush();
        _line.Write("\n"u8);
    }

    private void Append(ReadOnlySpan<byte> line)
    {
        if (_stream == null || (_currentBytes > 0 && _currentBytes + line.Length > _options.MaxFileBytes))
        {
            Rotate();
        }

        MGuard.NotNull(_stream).Write(line);
        _currentBytes += line.Length;
    }

    private void Rotate()
    {
        CloseCurrent(durable: false);
        Directory.CreateDirectory(_options.Directory);

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 0; ; attempt++)
        {
            string path = Path.Combine(_options.Directory, $"{_options.FilePrefix}-{stamp}-{_sequence++:D3}.ndjson");
            try
            {
                _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, StreamBufferBytes);
                _currentBytes = 0;
                break;
            }
            catch (IOException ex) when (File.Exists(path) && attempt < 1000)
            {
                // The name is taken (an earlier run in the same second): try the next sequence number.
                MLogSelfDiagnostics.Report("EcsFile.NameTaken", ex);
            }
        }

        ApplyRetention();
    }

    private void CloseCurrent(bool durable)
    {
        if (_stream == null)
        {
            return;
        }

        try
        {
            _stream.Flush(flushToDisk: durable);
        }
        finally
        {
            _stream.Dispose();
            _stream = null;
        }
    }

    private void ApplyRetention()
    {
        string[] files = Directory.GetFiles(_options.Directory, _options.FilePrefix + "-*.ndjson")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        for (int i = 0; i < files.Length - Math.Max(1, _options.RetainedFiles); i++)
        {
            try
            {
                File.Delete(files[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A reader without delete sharing still holds it: keep writing, try again on the next rotation.
                MLogSelfDiagnostics.Report("EcsFile.Retention", ex);
            }
        }
    }

    private sealed class MEcsFileLoggerProvider(MEcsFileSink sink) : ILoggerProvider, ISupportExternalScope
    {
        private readonly MEcsFileSink _sink = sink;
        private IExternalScopeProvider? _scopes;

        public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose()
        {
        }

        private sealed class FileLogger(MEcsFileLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    owner._sink.Capture(logLevel, category, state, exception, formatter, owner._scopes);
                }
            }
        }
    }
}
