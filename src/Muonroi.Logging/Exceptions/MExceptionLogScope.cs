namespace Muonroi.Logging.Exceptions;

/// <summary>
/// One diagnostic owner per failure. A boundary (HTTP request, consumed message, job run) opens a scope; the first
/// <see cref="IMLog"/> write that carries an exception reserves it, and later writes of the same failure inside the
/// same boundary are skipped. Outside any boundary nothing is deduplicated.
/// </summary>
/// <remarks>
/// Reservations live in the boundary root, so operations running in parallel under one boundary share them.
/// The key is the exception after <see cref="MExceptionLogPolicy.Unwrap"/>: a single-inner wrapper is the same
/// failure, a new exception that wraps another is a different one.
/// </remarks>
public static class MExceptionLogScope
{
    private static readonly AsyncLocal<Node?> CurrentNode = new();

    /// <summary>Whether the current boundary's caller asked for cancellation; <see langword="false"/> without a scope.</summary>
    public static bool CancellationExpected
    {
        get
        {
            Func<bool>? predicate = Live()?.Root.CancellationExpected;
            if (predicate == null)
            {
                return false;
            }

            try
            {
                return predicate();
            }
            catch (Exception ex)
            {
                MLogSelfDiagnostics.Report("ExceptionScope.CancellationPredicate", ex);
                return false;
            }
        }
    }

    /// <summary>Starts a new boundary: a fresh set of reported failures.</summary>
    /// <param name="cancellationExpected">Says whether a cancellation is one the caller asked for (client abort, host stopping).</param>
    /// <returns>A handle that ends the boundary.</returns>
    public static IDisposable BeginBoundary(Func<bool>? cancellationExpected = null)
    {
        return Push(new Node(parent: null, new Root(cancellationExpected)));
    }

    /// <summary>Starts an operation inside the current boundary, or a new boundary when there is none.</summary>
    /// <returns>A handle that ends the operation.</returns>
    public static IDisposable BeginOperation()
    {
        Node? parent = Live();
        return Push(new Node(parent, parent?.Root ?? new Root(null)));
    }

    /// <summary>Whether the failure was already written inside the current boundary.</summary>
    /// <param name="exception">The exception.</param>
    public static bool IsReported(Exception exception)
    {
        Root? root = Live()?.Root;
        return root != null && root.IsReported(MExceptionLogPolicy.Unwrap(MGuard.NotNull(exception)));
    }

    /// <summary>
    /// Reserves the failure for writing. Returns <see langword="null"/> when it is already reserved or written inside
    /// the current boundary; outside any boundary it always returns a lease.
    /// </summary>
    /// <param name="exception">The exception about to be written.</param>
    public static MExceptionReportLease? TryBeginReport(Exception exception)
    {
        Root? root = Live()?.Root;
        if (root == null)
        {
            return MExceptionReportLease.Unscoped;
        }

        Exception key = MExceptionLogPolicy.Unwrap(MGuard.NotNull(exception));
        return root.TryReserve(key) ? new MExceptionReportLease(root, key) : null;
    }

    private static IDisposable Push(Node node)
    {
        CurrentNode.Value = node;
        return node;
    }

    private static Node? Live()
    {
        Node? node = CurrentNode.Value;
        while (node is { IsDisposed: true })
        {
            node = node.Parent;
        }

        return node;
    }

    private sealed class Node(Node? parent, Root root) : IDisposable
    {
        public Node? Parent { get; } = parent;

        public Root Root { get; } = root;

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            if (ReferenceEquals(CurrentNode.Value, this))
            {
                // Pop to the first live ancestor (scopes can be disposed out of order).
                Node? ancestor = Parent;
                while (ancestor is { IsDisposed: true })
                {
                    ancestor = ancestor.Parent;
                }

                CurrentNode.Value = ancestor;
            }
        }
    }

    /// <summary>The boundary root: reservations and reported failures, guarded by one lock.</summary>
    internal sealed class Root(Func<bool>? cancellationExpected)
    {
        private readonly object _gate = new();
        private readonly ConditionalWeakTable<Exception, State> _failures = new();

        public Func<bool>? CancellationExpected { get; } = cancellationExpected;

        public bool IsReported(Exception key)
        {
            lock (_gate)
            {
                return _failures.TryGetValue(key, out State? state) && state.Reported;
            }
        }

        public bool TryReserve(Exception key)
        {
            lock (_gate)
            {
                if (_failures.TryGetValue(key, out _))
                {
                    return false;
                }

                _failures.Add(key, new State());
                return true;
            }
        }

        public void Complete(Exception key)
        {
            lock (_gate)
            {
                if (_failures.TryGetValue(key, out State? state))
                {
                    state.Reported = true;
                }
            }
        }

        public void Release(Exception key)
        {
            lock (_gate)
            {
                if (_failures.TryGetValue(key, out State? state) && !state.Reported)
                {
                    _failures.Remove(key);
                }
            }
        }

        private sealed class State
        {
            public bool Reported { get; set; }
        }
    }
}
