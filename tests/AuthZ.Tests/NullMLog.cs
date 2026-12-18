using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;

namespace Muonroi.AuthZ.Tests;

internal sealed class NullMLog<T> : IMLog<T>
{
    public IMLogContextScope BeginProperty(string key, object? value) => NullScope.Instance;
    public void Info(string messageTemplate, params object?[] args) { }
    public void Warn(string messageTemplate, params object?[] args) { }
    public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
    public void Debug(string messageTemplate, params object?[] args) { }
    public void InfoTrace(string messageTemplate, params object?[] args) { }
    public void InfoContext(string message, object? request = null, object? result = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
    public void ErrorContext(Exception ex, string message, object? request = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
    public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel logLevel) => false;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }

    private sealed class NullScope : IMLogContextScope
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
