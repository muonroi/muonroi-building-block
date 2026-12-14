namespace Muonroi.Logging.Context;

/// <summary>
/// Muonroi-owned ambient property stack that flows with the async execution context.
/// It is independent of the logging provider, so properties survive even when the host replaces
/// <see cref="ILoggerFactory"/> (for example with Serilog) and MEL external scopes are not observable.
/// </summary>
internal static class MLogAmbientContext
{
    private static readonly AsyncLocal<Node?> CurrentNode = new();

    /// <summary>Pushes <paramref name="properties"/>; dispose the result to pop them.</summary>
    public static IDisposable Push(IReadOnlyDictionary<string, object?> properties)
    {
        MGuard.NotNull(properties);
        var node = new Node(CurrentNode.Value, properties);
        CurrentNode.Value = node;
        return new PopScope(node);
    }

    /// <summary>Copies every active property into <paramref name="target"/>, outer scopes first so inner values win.</summary>
    public static void CopyTo(IDictionary<string, object?> target)
    {
        MGuard.NotNull(target);
        CopyFrom(CurrentNode.Value, target);
    }

    private static void CopyFrom(Node? node, IDictionary<string, object?> target)
    {
        if (node is null)
        {
            return;
        }

        CopyFrom(node.Parent, target);
        foreach (KeyValuePair<string, object?> pair in node.Properties)
        {
            target[pair.Key] = pair.Value;
        }
    }

    private sealed record Node(Node? Parent, IReadOnlyDictionary<string, object?> Properties);

    private sealed class PopScope(Node node) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Out-of-order dispose: an inner scope is still active, so leave the stack unchanged.
            if (ReferenceEquals(CurrentNode.Value, node))
            {
                CurrentNode.Value = node.Parent;
            }
        }
    }
}
