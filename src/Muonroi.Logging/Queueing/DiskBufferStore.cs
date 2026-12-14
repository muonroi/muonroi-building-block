namespace Muonroi.Logging.Queueing;

/// <summary>
/// Handles disk buffering for log events to ensure zero-data-loss when memory queues are full or during graceful shutdown.
/// </summary>
public sealed class DiskBufferStore
{
    private readonly string _bufferDirectory;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly object _writeLock = new();

    private sealed class BufferedLogEventDto
    {
        public DateTimeOffset Timestamp { get; set; }
        public LogLevel Level { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public string MessageTemplate { get; set; } = string.Empty;
        public string[] Properties { get; set; } = [];
        public string? ExceptionString { get; set; }
        public string? ExceptionType { get; set; }
        public Dictionary<string, string?>? Scope { get; set; }
    }
    /// <summary>
    /// Initializes a new instance of the <see cref="DiskBufferStore"/> class.
    /// </summary>
    /// <param name="bufferDirectory">The directory to store log buffers. Defaults to `.logbuffer`.</param>
    public DiskBufferStore(string? bufferDirectory = null)
    {
        _bufferDirectory = bufferDirectory ?? Path.Combine(AppContext.BaseDirectory, ".logbuffer");
        
        if (!Directory.Exists(_bufferDirectory))
        {
            Directory.CreateDirectory(_bufferDirectory);
        }

        _jsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };
    }

    /// <summary>
    /// Synchronously writes a batch of log events to a new buffer file.
    /// Typically used during shutdown drain when async is not reliable.
    /// </summary>
    public void WriteBatch(IReadOnlyCollection<LogEvent> events, string prefix = "drain")
    {
        if (events.Count == 0) return;

        string filePath = Path.Combine(_bufferDirectory, $"{prefix}_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss_ffff}_{Guid.NewGuid():N}.logbuffer");
        
        try
        {
            lock (_writeLock)
            {
                using var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream);
                
                foreach (LogEvent logEvent in events)
                {
                    var dto = new BufferedLogEventDto
                    {
                        Timestamp = logEvent.Timestamp,
                        Level = logEvent.Level,
                        CategoryName = logEvent.CategoryName,
                        MessageTemplate = logEvent.MessageTemplate,
                        Properties = logEvent.Properties.Select(p => p?.ToString() ?? string.Empty).ToArray(),
                        ExceptionString = logEvent.Exception?.ToString(),
                        ExceptionType = logEvent.Exception?.GetType().FullName,
                        Scope = logEvent.Scope?.ToDictionary(p => p.Key, p => p.Value?.ToString(), StringComparer.Ordinal)
                    };
                    
                    string json = JsonSerializer.Serialize(dto, _jsonOptions);
                    writer.WriteLine(json);
                }
            }
        }
        catch (Exception ex)
        {
            // Failsafe: report instead of crashing the caller.
            MLogSelfDiagnostics.Report("DiskBuffer.Write", new IOException($"Failed to write disk buffer '{filePath}'.", ex));
        }
    }

    /// <summary>
    /// Reads and deletes orphaned buffer files from previous runs.
    /// </summary>
    public IEnumerable<LogEvent> ReadAndCleanupOrphanedBuffers()
    {
        if (!Directory.Exists(_bufferDirectory)) yield break;

        string[] files = Directory.GetFiles(_bufferDirectory, "*.logbuffer");
        foreach (string file in files)
        {
            List<LogEvent>? events = ReadFile(file);
            if (events == null) continue;

            foreach (LogEvent e in events)
            {
                yield return e;
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception ex)
            {
                MLogSelfDiagnostics.Report("DiskBuffer.Delete", ex);
            }
        }
    }

    private List<LogEvent>? ReadFile(string file)
    {
        var list = new List<LogEvent>();
        try
        {
            foreach (string line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                BufferedLogEventDto? dto = null;
                try
                {
                    dto = JsonSerializer.Deserialize<BufferedLogEventDto>(line, _jsonOptions);
                }
                catch (Exception ex)
                {
                    // Corrupted line: skip it, keep the rest of the file.
                    MLogSelfDiagnostics.Report("DiskBuffer.ReadLine", ex);
                }

                if (dto != null)
                {
                    list.Add(new LogEvent
                    {
                        Timestamp = dto.Timestamp,
                        Level = dto.Level,
                        CategoryName = dto.CategoryName,
                        MessageTemplate = dto.MessageTemplate,
                        Properties = dto.Properties.Cast<object?>().ToArray(),
                        Exception = dto.ExceptionString != null ? new Exception($"Recovered {dto.ExceptionType}: {dto.ExceptionString}") : null,
                        Scope = dto.Scope?.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.Ordinal),
                        IsPriority = dto.Level >= LogLevel.Error
                    });
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Read", new IOException($"Failed to read disk buffer '{file}'.", ex));
            return null;
        }
    }
}
