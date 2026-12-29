// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Logging.Context;

/// <summary>
/// Muonroi-owned ambient property stack that flows with the async execution context.
/// It is independent of the logging provider, so properties survive even when the host replaces
/// <see cref="ILoggerFactory"/> (for example with Serilog) and MEL external scopes are not observable.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class MLogAmbientContext
{
    private static readonly AsyncLocal<Node?> CurrentNode = new();

    /// <summary>Pushes <paramref name="properties"/>; dispose the result to pop them.</summary>
    public static IDisposable Push(IReadOnlyDictionary<string, object?> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var node = new Node(CurrentNode.Value, properties);
        CurrentNode.Value = node;
        return new PopScope(node);
    }

    /// <summary>Reads one key from the live ambient scopes, newest first, without copying them.</summary>
    public static bool TryGetValue(string key, out object? value)
    {
        for (Node? node = CurrentNode.Value; node is not null; node = node.Parent)
        {
            if (!node.IsDisposed && node.Properties.TryGetValue(key, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>Copies every active property into <paramref name="target"/>, outer scopes first so inner values win.</summary>
    public static void CopyTo(IDictionary<string, object?> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        List<Node>? active = null;
        for (Node? node = CurrentNode.Value; node is not null; node = node.Parent)
        {
            if (!node.IsDisposed)
            {
                (active ??= []).Add(node);
            }
        }

        if (active is null)
        {
            return;
        }

        for (int i = active.Count - 1; i >= 0; i--)
        {
            foreach (KeyValuePair<string, object?> pair in active[i].Properties)
            {
                target[pair.Key] = pair.Value;
            }
        }
    }

    private sealed class Node(Node? parent, IReadOnlyDictionary<string, object?> properties)
    {
        private int _disposed;

        public Node? Parent { get; } = parent;

        public IReadOnlyDictionary<string, object?> Properties { get; } = properties;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool MarkDisposed() => Interlocked.Exchange(ref _disposed, 1) == 0;
    }

    private sealed class PopScope(Node node) : IDisposable
    {
        public void Dispose()
        {
            if (!node.MarkDisposed())
            {
                return;
            }

            // A disposed node never contributes again. When it is the current node, pop it together with any
            // ancestors that were disposed out of order, so the chain cannot grow in a long-running flow.
            if (ReferenceEquals(CurrentNode.Value, node))
            {
                Node? current = node.Parent;
                while (current is { IsDisposed: true })
                {
                    current = current.Parent;
                }

                CurrentNode.Value = current;
            }
        }
    }
}
