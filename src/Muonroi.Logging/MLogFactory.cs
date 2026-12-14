namespace Muonroi.Logging;

/// <summary>
/// Default implementation of <see cref="IMLogFactory"/>.
/// </summary>
public sealed class MLogFactory(
    ILoggerFactory loggerFactory,
    ISystemExecutionContextAccessor accessor,
    IMLogContext logContext,
    IMTraceContext? traceContext = null,
    IMLogArgumentResolver? resolver = null,
    IExceptionClassifier? exceptionClassifier = null,
    IInterceptedLogWriter? interceptor = null) : IMLogFactory
{
    private readonly ILoggerFactory _loggerFactory = MGuard.NotNull(loggerFactory);
    private readonly ISystemExecutionContextAccessor _accessor = MGuard.NotNull(accessor);
    private readonly IMLogContext _logContext = MGuard.NotNull(logContext);
    private readonly IMLogArgumentResolver _resolver = resolver ?? new MLogArgumentResolver();
    private readonly IExceptionClassifier? _exceptionClassifier = exceptionClassifier;
    private readonly IInterceptedLogWriter _interceptor = interceptor ?? new InterceptedLogWriter();

    /// <inheritdoc />
    public IMLog<T> CreateLogger<T>()
    {
        return new MLog<T>(_loggerFactory.CreateLogger<T>(), _accessor, _logContext, traceContext, _resolver, _exceptionClassifier, _interceptor);
    }

    /// <inheritdoc />
    public IMLog CreateLogger(string categoryName)
    {
        return new MLogNonGeneric(categoryName, _loggerFactory.CreateLogger(categoryName), _accessor, _logContext, traceContext, _resolver, _exceptionClassifier, _interceptor);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _loggerFactory.Dispose();
    }
}

/// <summary>
/// Non-generic implementation of <see cref="IMLog"/>.
/// </summary>
internal sealed class MLogNonGeneric(
    string categoryName,
    ILogger inner,
    ISystemExecutionContextAccessor accessor,
    IMLogContext logContext,
    IMTraceContext? traceContext = null,
    IMLogArgumentResolver? resolver = null,
    IExceptionClassifier? exceptionClassifier = null,
    IInterceptedLogWriter? interceptor = null) : IMLog
{
    private readonly MLogCore _core = new(
        categoryName,
        inner,
        accessor,
        logContext,
        traceContext,
        resolver ?? new MLogArgumentResolver(),
        exceptionClassifier,
        interceptor ?? new InterceptedLogWriter());

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _core.BeginScope(state);

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => _core.IsEnabled(logLevel);

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => _core.Log(logLevel, eventId, state, exception, formatter);

    /// <inheritdoc />
    public IMLogContextScope BeginProperty(string key, object? value) => _core.BeginProperty(key, value);

    /// <inheritdoc />
    public void Info(string messageTemplate, params object?[] args) => _core.Info(messageTemplate, args);

    /// <inheritdoc />
    public void Warn(string messageTemplate, params object?[] args) => _core.Warn(messageTemplate, args);

    /// <inheritdoc />
    public void Error(Exception? ex, string messageTemplate, params object?[] args) => _core.Error(ex, messageTemplate, args);

    /// <inheritdoc />
    public void Debug(string messageTemplate, params object?[] args) => _core.Debug(messageTemplate, args);

    /// <inheritdoc />
    public void InfoTrace(string messageTemplate, params object?[] args) => _core.InfoTrace(messageTemplate, args);

    /// <inheritdoc />
    public void InfoContext(string message, object? request = null, object? result = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.InfoContext(message, request, result, memberName, filePath, lineNumber);

    /// <inheritdoc />
    public void ErrorContext(Exception ex, string message, object? request = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.ErrorContext(ex, message, request, memberName, filePath, lineNumber);

    /// <inheritdoc />
    public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.Audit(action, objectType, objectId, isSuccess, previousStatus, newStatus, extraData, memberName, filePath, lineNumber);
}
