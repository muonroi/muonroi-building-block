using System.Diagnostics.CodeAnalysis;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Zero-dependency, per-request <see cref="AsyncLocal{T}"/> branch coverage collector used by
/// <c>CoverageGuidedFuzzEngine</c> (<c>MSEC307</c>) to guide corpus evolution into nested <c>if</c>/<c>else</c>/<c>switch</c>
/// branches. Overhead outside an active fuzz scope is a single <see langword="null"/> check.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Zero-dependency OSS Abstractions package uses standard BCL validation.")]
public static class SecurityBranchCoverageTracker
{
    private static readonly AsyncLocal<BranchHitAccumulator?> CurrentAccumulator = new();
    private static BranchHitAccumulator? _fallbackAccumulator;

    /// <summary>Gets a value indicating whether an ambient coverage-guided fuzz request scope is active.</summary>
    public static bool IsScopeActive => CurrentAccumulator.Value is not null || Volatile.Read(ref _fallbackAccumulator) is not null;

    /// <summary>
    /// Begins an isolated per-request branch-hit capture scope. Dispose the returned handle after the request completes
    /// to restore the outer scope.
    /// </summary>
    /// <returns>An active <see cref="SecurityBranchCoverageScope"/>.</returns>
    public static SecurityBranchCoverageScope BeginScope()
    {
        BranchHitAccumulator? previous = CurrentAccumulator.Value;
        BranchHitAccumulator? previousFallback = Volatile.Read(ref _fallbackAccumulator);
        BranchHitAccumulator current = new();
        CurrentAccumulator.Value = current;
        Volatile.Write(ref _fallbackAccumulator, current);
        return new SecurityBranchCoverageScope(current, previous, previousFallback);
    }

    /// <summary>
    /// Records an integer branch identifier hit during the active fuzz request (no-op when no fuzz scope is active).
    /// </summary>
    /// <param name="branchId">Deterministic branch identifier (for example emitted by a source generator or probe).</param>
    public static void RecordBranch(int branchId)
    {
        BranchHitAccumulator? acc = CurrentAccumulator.Value ?? Volatile.Read(ref _fallbackAccumulator);
        acc?.Record(branchId);
    }

    /// <summary>
    /// Records a named branch identifier hit during the active fuzz request (no-op when no fuzz scope is active).
    /// </summary>
    /// <param name="branchKey">Deterministic branch key (for example <c>"OrderService.Approve:HighValueBranch"</c>).</param>
    public static void RecordBranch(string branchKey)
    {
        BranchHitAccumulator? acc = CurrentAccumulator.Value ?? Volatile.Read(ref _fallbackAccumulator);
        if (acc is null || string.IsNullOrEmpty(branchKey))
        {
            return;
        }

        acc.Record(ComputeStableFnv1a32(branchKey));
    }

    private static int ComputeStableFnv1a32(string text)
    {
        unchecked
        {
            uint hash = 2166136261U;
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= 16777619U;
            }

            return (int)hash;
        }
    }

    internal sealed class BranchHitAccumulator
    {
        private readonly object _sync = new();
        private readonly HashSet<int> _hits = [];

        public void Record(int branchId)
        {
            lock (_sync)
            {
                _hits.Add(branchId);
            }
        }

        public IReadOnlyList<int> SnapshotOrdered()
        {
            lock (_sync)
            {
                if (_hits.Count == 0)
                {
                    return [];
                }

                int[] arr = [.. _hits];
                Array.Sort(arr);
                return arr;
            }
        }
    }

    /// <summary>
    /// Disposable handle representing a single fuzz request's branch-hit capture window.
    /// </summary>
    public sealed class SecurityBranchCoverageScope : IDisposable
    {
        private readonly BranchHitAccumulator _current;
        private readonly BranchHitAccumulator? _previous;
        private readonly BranchHitAccumulator? _previousFallback;
        private bool _disposed;

        internal SecurityBranchCoverageScope(
            BranchHitAccumulator current,
            BranchHitAccumulator? previous,
            BranchHitAccumulator? previousFallback)
        {
            _current = current;
            _previous = previous;
            _previousFallback = previousFallback;
        }

        /// <summary>Returns the sorted distinct branch IDs recorded during this request scope.</summary>
        public IReadOnlyList<int> GetHitBranches() => _current.SnapshotOrdered();

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentAccumulator.Value = _previous;
            Volatile.Write(ref _fallbackAccumulator, _previousFallback);
        }
    }
}
