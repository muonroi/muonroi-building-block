namespace Muonroi.Logging.Context;

/// <summary>
/// Builds the property snapshot that travels with a queued record. Must run on the calling thread:
/// it reads AsyncLocal state (scopes, ambient properties, <see cref="Activity.Current"/>) that the
/// background processor cannot see.
/// </summary>
internal static class LogScopeSnapshot
{
    public static IReadOnlyDictionary<string, object?> Capture(MLogScopeCaptureProvider? external, DateTimeOffset timestamp)
    {
        var snapshot = new Dictionary<string, object?>(StringComparer.Ordinal);
        external?.CopyTo(snapshot);
        MLogAmbientContext.CopyTo(snapshot);

        Activity? activity = Activity.Current;
        if (activity is { IdFormat: ActivityIdFormat.W3C })
        {
            snapshot.TryAdd(LogPropertyConventions.TraceId, activity.TraceId.ToString());
            snapshot.TryAdd(LogPropertyConventions.SpanId, activity.SpanId.ToString());
        }

        snapshot[LogPropertyConventions.EventCreated] = timestamp.ToString("O", CultureInfo.InvariantCulture);
        return snapshot;
    }
}
