namespace Muonroi.Logging.Diagnostics;

/// <summary>
/// Reports failures that the logging pipeline must swallow to protect the caller (disk buffer, sinks,
/// spill). Lines go straight to stderr, never back into the pipeline being diagnosed.
/// </summary>
internal static class MLogSelfDiagnostics
{
    private static readonly object Gate = new();

    /// <summary>Test seam: when set, lines are written here instead of <see cref="Console.Error"/>.</summary>
    internal static TextWriter? Output { get; set; }

    /// <summary>Writes <c>[Muonroi.Logging] {operation}: {exception type}: {message}</c>.</summary>
    /// <param name="operation">Where the failure happened, as <c>Area.Operation</c>.</param>
    /// <param name="ex">The swallowed exception.</param>
    public static void Report(string operation, Exception ex)
    {
        string line = $"[Muonroi.Logging] {operation}: {ex.GetType().FullName}: {ex.Message}";
        lock (Gate)
        {
            (Output ?? Console.Error).WriteLine(line);
        }
    }
}
