using System.Collections.Concurrent;
using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Core.Execution;

/// <summary>
/// Thread-safe in-memory <see cref="IRuleIdempotencyStore"/> for
/// single-process hosts. Concurrent calls with the same key share one
/// execution; completed results are replayed until they expire
/// (default 24 hours) or are evicted to keep
/// the store within the configured maximum.
/// </summary>
/// <remarks>
/// Register as a singleton (the default <c>AddRuleEngine</c> registration
/// does) so dedupe spans requests. Multi-instance deployments need a shared
/// store implementation behind <see cref="IRuleIdempotencyStore"/> instead —
/// this store cannot dedupe across processes. Once an execution starts it
/// runs to completion even if the first caller stops waiting, so its result
/// is stored for the retry; the execution's own resource limits still bound
/// it. Failed executions are evicted immediately so retries can re-run.
/// </remarks>
public sealed class InMemoryRuleIdempotencyStore : IRuleIdempotencyStore
{
    private readonly TimeSpan _timeToLive;
    private readonly int _maxEntries;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryRuleIdempotencyStore"/> class.
    /// </summary>
    /// <param name="timeToLive">How long a completed result is replayed. Default 24 hours.</param>
    /// <param name="maxEntries">Maximum stored keys before eviction. Default 10,000.</param>
    public InMemoryRuleIdempotencyStore(TimeSpan? timeToLive = null, int maxEntries = 10_000)
    {
        MGuard.State(maxEntries > 0, "maxEntries must be positive.");
        MGuard.State(timeToLive is null || timeToLive > TimeSpan.Zero, "timeToLive must be positive or null.");
        _timeToLive = timeToLive ?? TimeSpan.FromHours(24);
        _maxEntries = maxEntries;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <inheritdoc />
    public async Task<RuleIdempotencyOutcome<T>> ExecuteOnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> execute,
        Func<T, T> clone,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(key, nameof(key));
        MGuard.NotNull(execute);
        MGuard.NotNull(clone);
        EvictExpired();

        Entry entry;
        bool created;
        lock (_gate)
        {
            created = !_entries.TryGetValue(key, out Entry? existing);
            entry = existing ?? new Entry(new Lazy<Task<object?>>(
                async () => await execute(CancellationToken.None).ConfigureAwait(false),
                LazyThreadSafetyMode.ExecutionAndPublication));
            if (created)
            {
                _entries[key] = entry;
                EvictOverflow(keepKey: key);
            }
        }

        if (created)
        {
            // Evict faulted executions even if nobody is waiting any more, so
            // the next call retries instead of replaying the failure.
            _ = entry.Work.Value.ContinueWith(
                t =>
                {
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        ((IDictionary<string, Entry>)_entries).Remove(
                            new KeyValuePair<string, Entry>(key, entry));
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        try
        {
            object? stored = await entry.Work.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (stored is T typed)
            {
                return new RuleIdempotencyOutcome<T>(clone(typed), WasReplayed: !created);
            }

            MGuard.State(false, $"Idempotency key '{key}' holds a result of an unexpected type.");
#pragma warning disable CS8604 // Unreachable: MGuard.State(false, ...) always throws.
            return new RuleIdempotencyOutcome<T>(clone(default), WasReplayed: !created);
#pragma warning restore CS8604
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
                                                 && !entry.Work.Value.IsCompleted)
        {
            // This caller stopped waiting; the shared execution continues and
            // its result stays stored for the retry.
            throw;
        }
        catch
        {
            // Failed executions are not cached: evict so a retry re-runs.
            // Only remove if the dictionary still holds this exact entry.
            ((IDictionary<string, Entry>)_entries).Remove(
                new KeyValuePair<string, Entry>(key, entry));
            throw;
        }
    }

    private void EvictExpired()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - _timeToLive;
        foreach ((string key, Entry entry) in _entries)
        {
            if (entry.CreatedAt < cutoff && entry.Work.IsValueCreated && entry.Work.Value.IsCompleted)
            {
                ((IDictionary<string, Entry>)_entries).Remove(new KeyValuePair<string, Entry>(key, entry));
            }
        }
    }

    private void EvictOverflow(string keepKey)
    {
        if (_entries.Count <= _maxEntries)
        {
            return;
        }

        foreach ((string key, Entry entry) in _entries
                     .Where(x => x.Key != keepKey && x.Value.Work.IsValueCreated && x.Value.Work.Value.IsCompleted)
                     .OrderBy(x => x.Value.CreatedAt))
        {
            if (_entries.Count <= _maxEntries)
            {
                break;
            }

            ((IDictionary<string, Entry>)_entries).Remove(new KeyValuePair<string, Entry>(key, entry));
        }
    }

    private sealed class Entry(Lazy<Task<object?>> work)
    {
        public Lazy<Task<object?>> Work { get; } = work;
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    }
}
