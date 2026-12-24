using System.Runtime.ExceptionServices;

namespace Muonroi.Logging.Ecs;

/// <summary>
/// Writes records as ECS NDJSON (one <see cref="MEcsDocumentWriter"/> document per line) to rotating files, for a log
/// shipper (Filebeat/Elastic Agent, Grafana Alloy/Promtail) to read. Each rotation starts a new file and never renames
/// one; files are opened with read/delete sharing so a shipper can follow and remove them. Message templates and scopes
/// are resolved by MEL itself (a private logger factory), so the document matches the <c>muonroi-ecs</c> console output.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards and exceptions.")]
public sealed class MEcsFileSink : IMLogRequiredSink, IDisposable
{
    private const int StreamBufferBytes = 64 * 1024;

    private readonly MEcsFileOptions _options;
    private readonly MEcsDocumentWriter _writer;
    private readonly ILoggerFactory _factory;
    private readonly ArrayBufferWriter<byte> _line = new(1024);
    private readonly object _lock = new();
    private readonly Regex _ownFileName;
    private Utf8JsonWriter? _json;
    private FileStream? _stream;
    private string? _currentPath;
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
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FilePrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxFileBytes, 1L);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetainedFiles, 1);
        ArgumentNullException.ThrowIfNull(masker);

        _options = options;
        _writer = new MEcsDocumentWriter(options, masker);
        // Retention touches only files this sink names: <prefix>-<yyyyMMdd>-<HHmmss>-<seq>.ndjson, nothing like "<prefix>-audit-…".
        _ownFileName = new Regex("^" + Regex.Escape(options.FilePrefix) + @"-\d{8}-\d{6}-\d{3,}\.ndjson$", RegexOptions.CultureInvariant);
        _factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new MEcsFileLoggerProvider(this)));
    }

    /// <summary>The number of durable (fsync) flushes so far.</summary>
    internal long DurableFlushCount => Interlocked.Read(ref _durableFlushes);

    /// <inheritdoc />
    public void Write(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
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

            if (durable && !File.Exists(_currentPath))
            {
                // Someone deleted the file we write to: an fsync would "succeed" on an unlinked file. Fail the receipt
                // and start a new file on the next write.
                string deleted = _currentPath ?? string.Empty;
                DropCurrent();
                throw new IOException(
                    $"ECS log file '{deleted}' was deleted while open; records written to it since the last durable flush are lost.",
                    new FileNotFoundException("The current ECS log file no longer exists.", deleted));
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

        if (_stream == null)
        {
            throw new InvalidOperationException("ECS log file stream was not initialized after rotation.");
        }

        _stream.Write(line);
        _currentBytes += line.Length;
    }

    private void Rotate()
    {
        // Durable: records already written to the old file are part of the next receipt too.
        CloseCurrent(durable: true);
        Directory.CreateDirectory(_options.Directory);

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 0; ; attempt++)
        {
            string path = Path.Combine(_options.Directory, $"{_options.FilePrefix}-{stamp}-{_sequence++:D3}.ndjson");
            try
            {
                _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, StreamBufferBytes);
                _currentPath = path;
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
        FileStream? stream = _stream;
        if (stream == null)
        {
            return;
        }

        // Detach first: a failed flush must not leave a disposed stream behind for the next write.
        _stream = null;
        _currentPath = null;
        try
        {
            stream.Flush(flushToDisk: durable);
            if (durable)
            {
                Interlocked.Increment(ref _durableFlushes);
            }
        }
        finally
        {
            DisposeQuietly(stream);
        }
    }

    private void DropCurrent()
    {
        FileStream? stream = _stream;
        _stream = null;
        _currentPath = null;
        if (stream != null)
        {
            DisposeQuietly(stream);
        }
    }

    private static void DisposeQuietly(FileStream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Dispose flushes the buffer again; the flush failure was already surfaced to the caller.
            MLogSelfDiagnostics.Report("EcsFile.Close", ex);
        }
    }

    private void ApplyRetention()
    {
        string[] files = Directory.GetFiles(_options.Directory, _options.FilePrefix + "-*.ndjson")
            .Where(f => _ownFileName.IsMatch(Path.GetFileName(f)) && !string.Equals(f, _currentPath, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        // The current file is one of the retained ones.
        for (int i = 0; i < files.Length - (Math.Max(1, _options.RetainedFiles) - 1); i++)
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
