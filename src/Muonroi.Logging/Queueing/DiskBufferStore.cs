namespace Muonroi.Logging.Queueing;

/// <summary>
/// Handles disk buffering for log events to ensure zero-data-loss when memory queues are full or during graceful shutdown.
/// </summary>
public sealed class DiskBufferStore
{
    private const string BufferExtension = ".logbuffer";
    private const string ClaimExtension = ".claimed";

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
    /// Claims the oldest spool file for replay by renaming it to <c>&lt;name&gt;.&lt;pid&gt;.claimed</c>. The rename is atomic,
    /// so two processes (or two stores) on one directory never replay the same file. Returns <see langword="null"/>
    /// when there is nothing to claim.
    /// </summary>
    public SpoolClaim? TryClaimNext()
    {
        if (!Directory.Exists(_bufferDirectory))
        {
            return null;
        }

        foreach (string file in Directory.GetFiles(_bufferDirectory, "*" + BufferExtension).OrderBy(f => f, StringComparer.Ordinal))
        {
            string claimed = file + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ClaimExtension;
            try
            {
                File.Move(file, claimed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process claimed or removed this file first: report and try the next one.
                MLogSelfDiagnostics.Report("DiskBuffer.Claim", ex);
                continue;
            }

            List<LogEvent>? events = ReadFile(claimed);
            if (events == null)
            {
                MoveBack(claimed);
                continue;
            }

            return new SpoolClaim(claimed, events);
        }

        return null;
    }

    /// <summary>Deletes a claimed file: every record in it was delivered.</summary>
    public void Ack(SpoolClaim claim)
    {
        MGuard.NotNull(claim);
        try
        {
            File.Delete(claim.Path);
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Ack", ex);
        }
    }

    /// <summary>Returns a claimed file to the spool so it is replayed again later.</summary>
    public void Release(SpoolClaim claim)
    {
        MGuard.NotNull(claim);
        MoveBack(claim.Path);
    }

    /// <summary>
    /// Returns claims left by a process that is no longer running (it crashed while replaying) to the spool.
    /// Claims of the current process and of running processes are left alone.
    /// </summary>
    /// <returns>The number of claims returned to the spool.</returns>
    public int ReclaimStaleClaims()
    {
        if (!Directory.Exists(_bufferDirectory))
        {
            return 0;
        }

        int reclaimed = 0;
        foreach (string claimed in Directory.GetFiles(_bufferDirectory, "*" + ClaimExtension))
        {
            int? owner = ClaimOwner(claimed);
            if (owner is int pid && pid != Environment.ProcessId && !IsRunning(pid) && MoveBack(claimed))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    private bool MoveBack(string claimedPath)
    {
        int end = claimedPath.LastIndexOf(BufferExtension, StringComparison.Ordinal);
        if (end < 0)
        {
            return false;
        }

        try
        {
            File.Move(claimedPath, claimedPath[..(end + BufferExtension.Length)]);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Release", ex);
            return false;
        }
    }

    private static int? ClaimOwner(string claimedPath)
    {
        // <name>.logbuffer.<pid>.claimed
        string withoutClaim = claimedPath[..^ClaimExtension.Length];
        int dot = withoutClaim.LastIndexOf('.');
        return dot >= 0 && int.TryParse(withoutClaim[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ? pid : null;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // Documented result of GetProcessById when no process has this id: the owner is gone. Not an error.
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Cannot inspect the process (exited meanwhile, or access denied): keep the claim to stay safe.
            MLogSelfDiagnostics.Report("DiskBuffer.ClaimOwner", ex);
            return true;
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

/// <summary>A spool file claimed for replay: delete it with <see cref="DiskBufferStore.Ack"/> once every record was
/// delivered, or return it with <see cref="DiskBufferStore.Release"/>.</summary>
/// <param name="path">The claimed file.</param>
/// <param name="events">The records it holds.</param>
public sealed class SpoolClaim(string path, IReadOnlyList<LogEvent> events)
{
    /// <summary>The claimed file.</summary>
    public string Path { get; } = path;

    /// <summary>The records it holds.</summary>
    public IReadOnlyList<LogEvent> Events { get; } = events;
}
