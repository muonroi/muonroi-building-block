using System.Diagnostics.Metrics;

namespace Muonroi.Logging.Diagnostics;

/// <summary>
/// The <c>Muonroi.Logging</c> meter: what the logging pipeline dropped, spilled to disk, replayed and failed to deliver.
/// Tags are bounded: <c>level</c> (trace, debug, info, warn, error, fatal, none) and <c>reason</c>
/// (queue_full, completed, spool_full, spool_unavailable, spool_failed, capture_failed, replay_failed). Muonroi.Observability adds
/// this meter to its OpenTelemetry setup.
/// </summary>
public static class MLogMetrics
{
    /// <summary>The meter name to add to an OpenTelemetry metrics pipeline.</summary>
    public const string MeterName = "Muonroi.Logging";

    internal const string QueueFull = "queue_full";
    internal const string Completed = "completed";
    internal const string SpoolFull = "spool_full";
    internal const string SpoolUnavailable = "spool_unavailable";
    internal const string SpoolFailed = "spool_failed";
    internal const string CaptureFailed = "capture_failed";
    internal const string ReplayFailed = "replay_failed";
    internal const string SinkRequired = "required";
    internal const string SinkObserver = "observer";

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MuonroiLogQueue, object?> Queues = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DiskBufferStore, object?> Spools = new();

    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>(
        "muonroi.log.dropped", "{record}", "Log records dropped by the pipeline.");

    private static readonly Counter<long> Spilled = Meter.CreateCounter<long>(
        "muonroi.log.spilled", "{record}", "Priority records written to the disk spool because the queue was full.");

    private static readonly Counter<long> Replayed = Meter.CreateCounter<long>(
        "muonroi.log.replayed", "{record}", "Records read back from the disk spool and delivered again.");

    private static readonly Counter<long> DeliveryFailures = Meter.CreateCounter<long>(
        "muonroi.log.delivery_failures", "{failure}", "Records a sink failed to take, or batches it failed to flush; tag sink=required|observer.");

    static MLogMetrics()
    {
        Meter.CreateObservableGauge("muonroi.log.queue.pending", ObservePending, "{record}", "Records waiting in the log queue.");
        Meter.CreateObservableGauge("muonroi.log.spool.bytes", ObserveSpoolBytes, "By", "Bytes held by the disk spool.");
    }

    internal static void RecordDropped(LogLevel level, string reason) =>
        Dropped.Add(1, new KeyValuePair<string, object?>("level", LevelName(level)), new KeyValuePair<string, object?>("reason", reason));

    internal static void RecordSpilled() => Spilled.Add(1);

    internal static void RecordReplayed(int count = 1) => Replayed.Add(count);

    internal static void RecordDeliveryFailure(string sink) => DeliveryFailures.Add(1, new KeyValuePair<string, object?>("sink", sink));

    internal static void Track(MuonroiLogQueue queue) => Queues.AddOrUpdate(queue, null);

    /// <summary>Queues the pending gauge still tracks (test probe).</summary>
    internal static int TrackedQueueCount => Queues.Count();

    internal static void Track(DiskBufferStore spool) => Spools.AddOrUpdate(spool, null);

    private static long ObserveSpoolBytes()
    {
        long bytes = 0;
        foreach (KeyValuePair<DiskBufferStore, object?> entry in Spools)
        {
            bytes += entry.Key.SpoolBytes;
        }

        return bytes;
    }

    private static long ObservePending()
    {
        long pending = 0;
        foreach (KeyValuePair<MuonroiLogQueue, object?> entry in Queues)
        {
            pending += entry.Key.Pending;
        }

        return pending;
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "error",
        LogLevel.Critical => "fatal",
        _ => "none"
    };
}
