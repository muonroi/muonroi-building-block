namespace Muonroi.SecurityTesting.Internal;

/// <summary>
/// Safe no-op fallback implementation of <see cref="IMLog{T}"/> used only when the target host
/// has not registered <c>AddMuonroiLogging()</c> in its service container.
/// </summary>
/// <typeparam name="T">Logger category type.</typeparam>
internal sealed class FallbackNullMLog<T> : IMLog<T>
{
    public static readonly FallbackNullMLog<T> Instance = new();

    private static readonly NoOpScope SharedScope = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => SharedScope;

    public bool IsEnabled(LogLevel logLevel) => false;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
    }

    public IMLogContextScope BeginProperty(string key, object? value) => SharedScope;

    public void Info(string messageTemplate, params object?[] args)
    {
    }

    public void Warn(string messageTemplate, params object?[] args)
    {
    }

    public void Error(Exception? ex, string messageTemplate, params object?[] args)
    {
    }

    public void Debug(string messageTemplate, params object?[] args)
    {
    }

    public void InfoTrace(string messageTemplate, params object?[] args)
    {
    }

    public void InfoContext(
        string message,
        object? request = null,
        object? result = null,
        [CallerMemberName] string memberName = "",
        [CallerFilePath] string filePath = "",
        [CallerLineNumber] int lineNumber = 0)
    {
    }

    public void ErrorContext(
        Exception ex,
        string message,
        object? request = null,
        [CallerMemberName] string memberName = "",
        [CallerFilePath] string filePath = "",
        [CallerLineNumber] int lineNumber = 0)
    {
    }

    public void Audit(
        string action,
        string objectType,
        string objectId,
        bool isSuccess = true,
        string? previousStatus = null,
        string? newStatus = null,
        object? extraData = null,
        [CallerMemberName] string memberName = "",
        [CallerFilePath] string filePath = "",
        [CallerLineNumber] int lineNumber = 0)
    {
    }

    private sealed class NoOpScope : IMLogContextScope
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Captures service descriptor metadata inspected at host-configuration time so <see cref="IApiAnatomyScanner"/>
/// can deterministically resolve all registered <see cref="DbContext"/> types and pipeline behaviors.
/// </summary>
internal sealed class RegisteredHostServiceCatalog
{
    public IReadOnlyList<Type> DbContextTypes { get; init; } = [];

    public bool HasDiagnosticsPipelineBehavior { get; init; }

    public bool HasRealTraceSessionStore { get; init; }
}
