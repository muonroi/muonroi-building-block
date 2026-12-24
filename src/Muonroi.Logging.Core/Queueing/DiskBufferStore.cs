namespace Muonroi.Logging.Queueing;

/// <summary>
/// The disk spool for priority log records that do not fit in the in-memory queue. Each spill is one NDJSON file;
/// files are claimed for replay, deleted only after delivery (<see cref="Ack"/>), returned on failure
/// (<see cref="Release(SpoolClaim)"/>) and set aside as <c>.failed</c> after <see cref="MaxReplayAttempts"/> failed replays.
/// Uses <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/> directly (no reflection serializer): trim/AOT safe.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class DiskBufferStore
{
    /// <summary>Failed replays of one file before it is set aside as <c>.failed</c>.</summary>
    public const int MaxReplayAttempts = 3;

    private const string BufferExtension = ".logbuffer";
    private const string ClaimExtension = ".claimed";
    private const string FailedExtension = ".failed";
    private const string JsonMarker = "$mlog.json";

    // Identifies this run of this process: a restart that reuses the PID (containers run as PID 1) is a new run.
    private static readonly string RunToken = CreateRunToken();

    private readonly string _bufferDirectory;
    private readonly long _maxBytes;
    private readonly object _writeLock = new();
    private readonly object _claimLock = new();
    private readonly Queue<string> _pending = new();
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private long _bytes;
    private long _listings;
    private int _capReported;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiskBufferStore"/> class.
    /// </summary>
    /// <param name="bufferDirectory">The directory to store log buffers. Defaults to `.logbuffer`.</param>
    /// <param name="maxBytes">The spool size cap, new file included. Past it, records are dropped and counted as
    /// <c>muonroi.log.dropped{reason=spool_full}</c>. Defaults to 64 MiB.</param>
    public DiskBufferStore(string? bufferDirectory = null, long maxBytes = 64 * 1024 * 1024)
    {
        _bufferDirectory = bufferDirectory ?? Path.Combine(AppContext.BaseDirectory, ".logbuffer");
        _maxBytes = maxBytes;

        if (!Directory.Exists(_bufferDirectory))
        {
            Directory.CreateDirectory(_bufferDirectory);
        }

        _bytes = SizeOf("*" + BufferExtension) + SizeOf("*" + ClaimExtension);
        MLogMetrics.Track(this);
    }

    /// <summary>Bytes held by the spool (pending and claimed files), as tracked by this store.</summary>
    internal long SpoolBytes => Interlocked.Read(ref _bytes);

    /// <summary>How many times the spool directory was listed for claims (test probe).</summary>
    internal long ListingCount => Interlocked.Read(ref _listings);

    /// <summary>
    /// Synchronously writes a batch of log events to a new buffer file. The batch is serialized first and the file is
    /// written whole (temporary name, then rename), so a failure never leaves a partial file. Returns
    /// <see langword="false"/> when not every event was written: past the size cap (<c>spool_full</c>) or on a
    /// failure (<c>spool_failed</c>); both are counted on <c>muonroi.log.dropped</c> per event and reported to stderr.
    /// </summary>
    public bool WriteBatch(IReadOnlyCollection<LogEvent> events, string prefix = "drain")
    {
        if (events.Count == 0) return true;

        var payload = new StringBuilder();
        var serialized = new List<LogEvent>(events.Count);
        foreach (LogEvent logEvent in events)
        {
            try
            {
                payload.Append(SerializeEvent(logEvent)).Append('\n');
                serialized.Add(logEvent);
            }
            catch (Exception ex)
            {
                MLogSelfDiagnostics.Report("DiskBuffer.Serialize", ex);
                MLogMetrics.RecordDropped(logEvent.Level, MLogMetrics.SpoolFailed);
            }
        }

        if (serialized.Count == 0)
        {
            return false;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString());
        string name = $"{prefix}_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss_ffff}_{Guid.NewGuid():N}";
        string filePath = Path.Combine(_bufferDirectory, name + BufferExtension);
        string tempPath = Path.Combine(_bufferDirectory, name + ".tmp");

        lock (_writeLock)
        {
            if (Interlocked.Read(ref _bytes) + bytes.Length > _maxBytes)
            {
                if (Interlocked.Exchange(ref _capReported, 1) == 0)
                {
                    MLogSelfDiagnostics.Report("DiskBuffer.Cap", new IOException(
                        $"Disk buffer '{_bufferDirectory}' reached its {_maxBytes}-byte cap; records are dropped until it drains."));
                }

                CountDropped(serialized, MLogMetrics.SpoolFull);
                return false;
            }

            try
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, filePath);
                Interlocked.Add(ref _bytes, bytes.Length);
            }
            catch (Exception ex)
            {
                MLogSelfDiagnostics.Report("DiskBuffer.Write", new IOException($"Failed to write disk buffer '{filePath}'.", ex));
                TryDelete(tempPath);
                CountDropped(serialized, MLogMetrics.SpoolFailed);
                return false;
            }
        }

        return serialized.Count == events.Count;
    }

    /// <summary>
    /// Claims the next spool file for replay by renaming it to <c>&lt;name&gt;.&lt;run&gt;.claimed</c>. The rename is
    /// atomic, so two processes (or two stores) on one directory never replay the same file. Files are taken in name
    /// order from one directory listing; the directory is listed again only when that list is used up, so a released
    /// file does not block the files after it. Returns <see langword="null"/> when there is nothing to claim.
    /// </summary>
    public SpoolClaim? TryClaimNext()
    {
        lock (_claimLock)
        {
            if (_pending.Count == 0)
            {
                if (!Directory.Exists(_bufferDirectory))
                {
                    return null;
                }

                Interlocked.Increment(ref _listings);
                ResyncSize();

                // Oldest first, whatever the file name prefix (drain_, fallback_priority_, redeliver_...).
                foreach (string file in Directory.GetFiles(_bufferDirectory, "*" + BufferExtension)
                    .OrderBy(File.GetLastWriteTimeUtc)
                    .ThenBy(f => f, StringComparer.Ordinal))
                {
                    _pending.Enqueue(file);
                }
            }

            while (_pending.TryDequeue(out string? file))
            {
                string claimed = file + "." + RunToken + ClaimExtension;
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
        }

        return null;
    }

    /// <summary>Deletes a claimed file: every record in it was delivered.</summary>
    public void Ack(SpoolClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        try
        {
            // Under the write lock: a resync must not see the file gone before its bytes are forgotten.
            lock (_writeLock)
            {
                long length = new FileInfo(claim.Path).Length;
                File.Delete(claim.Path);
                Forget(length);
            }

            _ = _failures.TryRemove(OriginalPath(claim.Path), out _);
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Ack", ex);
        }
    }

    /// <summary>
    /// Returns a claimed file to the spool after a failed replay, so it is tried again later. After
    /// <see cref="MaxReplayAttempts"/> failed replays the file is set aside as <c>&lt;name&gt;.logbuffer.failed</c>
    /// for inspection: it no longer counts against the cap, and its records are counted as
    /// <c>muonroi.log.dropped{reason=replay_failed}</c>.
    /// </summary>
    public void Release(SpoolClaim claim) => Release(claim, countAttempt: true);

    /// <summary>
    /// Returns a claimed file to the spool. With <paramref name="countAttempt"/> <see langword="false"/> the failure is
    /// not held against the file (the destination was down, not the file bad), so it never moves it to <c>.failed</c>.
    /// </summary>
    /// <param name="claim">The claim.</param>
    /// <param name="countAttempt">Whether this failure counts toward <see cref="MaxReplayAttempts"/>.</param>
    public void Release(SpoolClaim claim, bool countAttempt)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (!countAttempt)
        {
            MoveBack(claim.Path);
            return;
        }

        string original = OriginalPath(claim.Path);
        int failures = _failures.AddOrUpdate(original, 1, (_, count) => count + 1);
        if (failures < MaxReplayAttempts)
        {
            MoveBack(claim.Path);
            return;
        }

        _ = _failures.TryRemove(original, out _);
        try
        {
            lock (_writeLock)
            {
                long length = new FileInfo(claim.Path).Length;
                File.Move(claim.Path, original + FailedExtension);
                Forget(length);
            }

            CountDropped(claim.Events, MLogMetrics.ReplayFailed);
            MLogSelfDiagnostics.Report("DiskBuffer.Quarantine", new IOException(
                $"Disk buffer '{original}' failed {failures} replays; kept as '{original + FailedExtension}'."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Quarantine", ex);
            MoveBack(claim.Path);
        }
    }

    /// <summary>
    /// Returns claims left by an earlier run (a process that crashed while replaying, including one whose PID was
    /// reused, as after a container restart) to the spool. Claims of this run and of other live processes are kept.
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
            string? owner = ClaimOwner(claimed);
            if (owner != null && owner != RunToken && !IsAlive(owner) && MoveBack(claimed))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    private static string CreateRunToken()
    {
        using Process current = Process.GetCurrentProcess();
        return StartToken(current);
    }

    private static string StartToken(Process process) =>
        process.Id.ToString(CultureInfo.InvariantCulture) + "-" +
        process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);

    private static string OriginalPath(string claimedPath)
    {
        int end = claimedPath.LastIndexOf(BufferExtension, StringComparison.Ordinal);
        return end < 0 ? claimedPath : claimedPath[..(end + BufferExtension.Length)];
    }

    private bool MoveBack(string claimedPath)
    {
        string original = OriginalPath(claimedPath);
        if (original == claimedPath)
        {
            return false;
        }

        try
        {
            File.Move(claimedPath, original);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Release", ex);
            return false;
        }
    }

    // <name>.logbuffer.<pid>-<start ticks>.claimed
    private static string? ClaimOwner(string claimedPath)
    {
        string withoutClaim = claimedPath[..^ClaimExtension.Length];
        int dot = withoutClaim.LastIndexOf('.');
        return dot >= 0 ? withoutClaim[(dot + 1)..] : null;
    }

    private static bool IsAlive(string owner)
    {
        int dash = owner.IndexOf('-', StringComparison.Ordinal);
        if (!int.TryParse(dash < 0 ? owner : owner[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            // Same PID but another start time: the PID was reused, the owner is gone.
            return !process.HasExited && (dash < 0 || StartToken(process) == owner);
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

    // Files removed from outside the process (an operator, another store) are seen again here.
    private void ResyncSize()
    {
        lock (_writeLock)
        {
            long actual = SizeOf("*" + BufferExtension) + SizeOf("*" + ClaimExtension);
            Interlocked.Exchange(ref _bytes, actual);
            if (actual < _maxBytes)
            {
                Volatile.Write(ref _capReported, 0);
            }
        }
    }

    private long SizeOf(string pattern) =>
        Directory.GetFiles(_bufferDirectory, pattern).Sum(f => new FileInfo(f).Length);

    private void Forget(long length)
    {
        if (Interlocked.Add(ref _bytes, -length) < _maxBytes)
        {
            Volatile.Write(ref _capReported, 0);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MLogSelfDiagnostics.Report("DiskBuffer.Cleanup", ex);
        }
    }

    private static void CountDropped(IEnumerable<LogEvent> events, string reason)
    {
        foreach (LogEvent logEvent in events)
        {
            MLogMetrics.RecordDropped(logEvent.Level, reason);
        }
    }

    private static string SerializeEvent(LogEvent logEvent)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("Timestamp", logEvent.Timestamp);
            writer.WriteNumber("Level", (int)logEvent.Level);
            writer.WriteString("CategoryName", logEvent.CategoryName ?? string.Empty);
            writer.WriteString("MessageTemplate", logEvent.MessageTemplate ?? string.Empty);

            writer.WriteStartArray("Properties");
            if (logEvent.Properties != null)
            {
                foreach (object? prop in logEvent.Properties)
                {
                    WritePropertyValue(writer, prop);
                }
            }

            writer.WriteEndArray();
            writer.WriteBoolean("IsPriority", logEvent.IsPriority);

            if (logEvent.Exception != null)
            {
                writer.WriteString("ExceptionString", logEvent.Exception.ToString());
                writer.WriteString("ExceptionType", logEvent.Exception.GetType().FullName);
            }

            if (logEvent.Scope != null)
            {
                writer.WriteStartObject("Scope");
                foreach (KeyValuePair<string, object?> pair in logEvent.Scope)
                {
                    string? text = SafeText(pair.Value);
                    if (text == null)
                    {
                        writer.WriteNull(pair.Key);
                    }
                    else
                    {
                        writer.WriteString(pair.Key, text);
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // Integers, finite doubles, strings and bools stay native; MLogJson is kept raw under a marker; float, decimal,
    // ulong, NaN/Infinity and anything else become invariant text, so no value is rounded or rejected by JSON.
    private static void WritePropertyValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int or long or short or byte or sbyte or ushort or uint:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case double d when double.IsFinite(d):
                writer.WriteNumberValue(d);
                break;
            case MLogJson json:
                string raw = json.Json ?? "null";
                try
                {
                    using JsonDocument parsed = JsonDocument.Parse(raw);
                    writer.WriteStartObject();
                    writer.WritePropertyName(JsonMarker);
                    parsed.RootElement.WriteTo(writer);
                    writer.WriteEndObject();
                }
                catch (JsonException ex)
                {
                    MLogSelfDiagnostics.Report("DiskBuffer.JsonProperty", ex);
                    writer.WriteStringValue(raw);
                }

                break;
            default:
                string? safe = SafeText(value);
                if (safe == null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteStringValue(safe);
                }

                break;
        }
    }

    private static string? SafeText(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : value.ToString();
        }
        catch (Exception ex)
        {
            // A broken ToString must not cost the record: keep a placeholder.
            MLogSelfDiagnostics.Report("DiskBuffer.PropertyText", ex);
            return $"[ToString failed: {value.GetType().FullName}]";
        }
    }

    private static object? FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                // Cast each branch: a bare conditional would widen the long to double.
                return element.TryGetInt64(out long l) ? (object)l : element.GetDouble();
            case JsonValueKind.Object:
                int propCount = 0;
                bool hasMarker = false;
                JsonElement markerValue = default;
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    propCount++;
                    if (prop.NameEquals(JsonMarker))
                    {
                        hasMarker = true;
                        markerValue = prop.Value;
                    }
                }

                if (propCount == 1 && hasMarker)
                {
                    return new MLogJson(markerValue.ValueKind == JsonValueKind.Null ? "null" : markerValue.GetRawText());
                }

                return element.GetRawText();
            default:
                return element.GetRawText();
        }
    }

    private static LogEvent? DeserializeEvent(string line)
    {
        using JsonDocument doc = JsonDocument.Parse(line);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        DateTimeOffset timestamp = default;
        if (root.TryGetProperty("Timestamp", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.String)
        {
            timestamp = tsEl.GetDateTimeOffset();
        }

        LogLevel level = LogLevel.None;
        if (root.TryGetProperty("Level", out JsonElement lvlEl))
        {
            if (lvlEl.ValueKind == JsonValueKind.Number && lvlEl.TryGetInt32(out int lvlInt))
            {
                level = (LogLevel)lvlInt;
            }
            else if (lvlEl.ValueKind == JsonValueKind.String && Enum.TryParse(lvlEl.GetString(), ignoreCase: true, out LogLevel parsedLevel))
            {
                level = parsedLevel;
            }
        }

        string categoryName = root.TryGetProperty("CategoryName", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.String
            ? catEl.GetString() ?? string.Empty
            : string.Empty;

        string messageTemplate = root.TryGetProperty("MessageTemplate", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String
            ? msgEl.GetString() ?? string.Empty
            : string.Empty;

        object?[] properties = [];
        if (root.TryGetProperty("Properties", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Array)
        {
            var propList = new List<object?>(propsEl.GetArrayLength());
            foreach (JsonElement item in propsEl.EnumerateArray())
            {
                propList.Add(FromElement(item));
            }

            properties = propList.ToArray();
        }

        bool isPriority = root.TryGetProperty("IsPriority", out JsonElement priEl) && priEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? priEl.GetBoolean()
            : level >= LogLevel.Error;

        string? exceptionString = root.TryGetProperty("ExceptionString", out JsonElement exStrEl) && exStrEl.ValueKind == JsonValueKind.String
            ? exStrEl.GetString()
            : null;
        string? exceptionType = root.TryGetProperty("ExceptionType", out JsonElement exTypeEl) && exTypeEl.ValueKind == JsonValueKind.String
            ? exTypeEl.GetString()
            : null;

        Dictionary<string, object?>? scope = null;
        if (root.TryGetProperty("Scope", out JsonElement scopeEl) && scopeEl.ValueKind == JsonValueKind.Object)
        {
            scope = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (JsonProperty entry in scopeEl.EnumerateObject())
            {
                scope[entry.Name] = entry.Value.ValueKind == JsonValueKind.Null ? null : entry.Value.GetString();
            }
        }

        return new LogEvent
        {
            Timestamp = timestamp,
            Level = level,
            CategoryName = categoryName,
            MessageTemplate = messageTemplate,
            Properties = properties,
            Exception = exceptionString != null ? new Exception($"Recovered {exceptionType}: {exceptionString}") : null,
            Scope = scope,
            IsPriority = isPriority
        };
    }

    private List<LogEvent>? ReadFile(string file)
    {
        var list = new List<LogEvent>();
        try
        {
            foreach (string line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                LogEvent? logEvent = null;
                try
                {
                    logEvent = DeserializeEvent(line);
                }
                catch (Exception ex)
                {
                    // Corrupted line: skip it, keep the rest of the file.
                    MLogSelfDiagnostics.Report("DiskBuffer.ReadLine", ex);
                }

                if (logEvent != null)
                {
                    list.Add(logEvent);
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
/// delivered, or return it with <see cref="DiskBufferStore.Release(SpoolClaim)"/>.</summary>
/// <param name="path">The claimed file.</param>
/// <param name="events">The records it holds.</param>
public sealed class SpoolClaim(string path, IReadOnlyList<LogEvent> events)
{
    /// <summary>The claimed file.</summary>
    public string Path { get; } = path;

    /// <summary>The records it holds.</summary>
    public IReadOnlyList<LogEvent> Events { get; } = events;
}
