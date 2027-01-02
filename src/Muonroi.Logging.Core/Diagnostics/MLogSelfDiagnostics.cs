// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Logging.Diagnostics;

/// <summary>
/// Reports failures that the logging pipeline must swallow to protect the caller (disk buffer, sinks,
/// spill). Lines go straight to stderr, never back into the pipeline being diagnosed.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class MLogSelfDiagnostics
{
    private static readonly object Gate = new();

    /// <summary>Test seam: when set, lines are written here instead of <see cref="Console.Error"/>.</summary>
    public static TextWriter? Output { get; set; }

    /// <summary>Writes <c>[Muonroi.Logging] {operation}: {exception type}: {message}</c>.</summary>
    /// <param name="operation">Where the failure happened, as <c>Area.Operation</c>.</param>
    /// <param name="ex">The swallowed exception.</param>
    public static void Report(string operation, Exception ex)
    {
        Write($"[Muonroi.Logging] {operation}: {ex.GetType().FullName}: {ex.Message}");
    }

    /// <summary>
    /// Writes <c>[Muonroi.Logging] {operation}: {exception type}: {masked message}</c>. Use it when the
    /// exception message may carry user data: the caller passes an already masked (or omitted) message.
    /// </summary>
    /// <param name="operation">Where the failure happened, as <c>Area.Operation</c>.</param>
    /// <param name="exceptionType">The full name of the swallowed exception type.</param>
    /// <param name="maskedMessage">A message that is safe to write.</param>
    public static void Report(string operation, string exceptionType, string maskedMessage)
    {
        Write($"[Muonroi.Logging] {operation}: {exceptionType}: {maskedMessage}");
    }

    private static void Write(string line)
    {
        lock (Gate)
        {
            (Output ?? Console.Error).WriteLine(line);
        }
    }
}
