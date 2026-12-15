namespace Muonroi.Logging;

/// <summary>
/// Shared implementation behind <see cref="MLog{T}"/> and <see cref="MLogNonGeneric"/>.
/// Every write runs inside the execution-context scope (tenant, user, correlation).
/// </summary>
internal sealed class MLogCore(
    string categoryName,
    ILogger inner,
    ISystemExecutionContextAccessor accessor,
    IMLogContext logContext,
    IMTraceContext? traceContext,
    IMLogArgumentResolver resolver,
    IExceptionClassifier? classifier,
    IInterceptedLogWriter writer) : IMLog
{
    private const string InfoContextTemplate =
        "{Message} | Caller: {CallerMemberName} at {CallerFilePath}:{CallerLineNumber} | Request: {@Request} | Result: {@Result}";
    private const string ErrorContextTemplate =
        "{Message} | ErrorCode: {ErrorCode} | Retryable: {Retryable} | Caller: {CallerMemberName} at {CallerFilePath}:{CallerLineNumber} | Request: {@Request}";
    private const string AuditTemplate =
        "Audit: {AuditAction} on {ObjectType} {ObjectId} | Success: {IsSuccess} | Prev: {PreviousStatus} | New: {NewStatus} | Data: {@ExtraData} | Caller: {CallerMemberName}";

    private readonly string _categoryName = MGuard.NotEmpty(categoryName);
    private readonly ILogger _inner = MGuard.NotNull(inner);
    private readonly ISystemExecutionContextAccessor _accessor = MGuard.NotNull(accessor);
    private readonly IMLogContext _logContext = MGuard.NotNull(logContext);
    private readonly IMLogArgumentResolver _resolver = MGuard.NotNull(resolver);
    private readonly IInterceptedLogWriter _writer = MGuard.NotNull(writer);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        IDisposable? contextScope = BeginExecutionScope();
        // Key/value scopes also go to the ambient store so they survive a replaced ILoggerFactory.
        IDisposable? ambientScope = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? MLogAmbientContext.Push(ToProperties(pairs))
            : null;
        IDisposable? innerScope = _inner.BeginScope(state);
        return new CombinedScope(contextScope, new CombinedScope(ambientScope, innerScope));
    }

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!_inner.IsEnabled(logLevel))
        {
            return;
        }

        (string template, object?[] args) = MLogStateExtractor.Extract(state, exception, formatter);
        Emit(logLevel, exception, template, args);
    }

    public IMLogContextScope BeginProperty(string key, object? value) => _logContext.PushProperty(key, value);

    public void Info(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Information, null, messageTemplate, args);
        RecordTrace("INFO", messageTemplate, args);
    }

    public void Warn(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Warning, null, messageTemplate, args);
        RecordTrace("WARN", messageTemplate, args);
    }

    public void Error(Exception? ex, string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Error, ex, messageTemplate, args);
        RecordTrace("ERROR", messageTemplate, args, ex);
    }

    public void Debug(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Debug, null, messageTemplate, args);
        RecordTrace("DEBUG", messageTemplate, args);
    }

    public void InfoTrace(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Trace, null, messageTemplate, args);
        RecordTrace("TRACE", messageTemplate, args);
    }

    public void InfoContext(string message, object? request = null, object? result = null, string memberName = "", string filePath = "", int lineNumber = 0)
    {
        if (!_inner.IsEnabled(LogLevel.Information))
        {
            return;
        }

        Emit(LogLevel.Information, null, InfoContextTemplate,
            [message, memberName, filePath, lineNumber, _resolver.Resolve(request), _resolver.Resolve(result)]);
        RecordTrace("INFO", "{Message} | Caller: {CallerMemberName}", [message, memberName]);
    }

    public void ErrorContext(Exception ex, string message, object? request = null, string memberName = "", string filePath = "", int lineNumber = 0)
    {
        if (!_inner.IsEnabled(LogLevel.Error))
        {
            return;
        }

        ExceptionClassification classification = Classify(ex);
        Emit(LogLevel.Error, ex, ErrorContextTemplate,
            [message, classification.ErrorCode, classification.Retryable, memberName, filePath, lineNumber, _resolver.Resolve(request)]);
        RecordTrace("ERROR", "{Message} | ErrorCode: {ErrorCode} | Caller: {CallerMemberName}", [message, classification.ErrorCode, memberName], ex);
    }

    public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, string memberName = "", string filePath = "", int lineNumber = 0)
    {
        if (!_inner.IsEnabled(LogLevel.Information))
        {
            return;
        }

        using IMLogContextScope? auditScope = _logContext.PushProperties(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [LogPropertyConventions.EventKind] = "audit",
            [LogPropertyConventions.EventCategory] = "business"
        });

        Emit(LogLevel.Information, null, AuditTemplate,
            [action, objectType, objectId, isSuccess, previousStatus, newStatus, _resolver.Resolve(extraData), memberName]);
        RecordTrace("AUDIT", "Audit: {AuditAction} on {ObjectType} {ObjectId} | Success: {IsSuccess}", [action, objectType, objectId, isSuccess]);
    }

    private void Emit(LogLevel level, Exception? exception, string messageTemplate, object?[] args)
    {
        // Disabled level: skip context capture entirely (no accessor call, no scope allocation).
        if (!_inner.IsEnabled(level))
        {
            return;
        }

        if (exception == null)
        {
            using IDisposable? scope = BeginExecutionScope();
            _writer.Write(_categoryName, level, _inner, messageTemplate, args);
            return;
        }

        // One owner per failure: inside a boundary, a failure already written is not written again.
        using MExceptionReportLease? lease = MExceptionLogScope.TryBeginReport(exception, level);
        if (lease == null)
        {
            return;
        }

        bool written;
        using (BeginExecutionScope(exception))
        {
            if (_writer is InterceptedLogWriter interceptedWriter)
            {
                written = interceptedWriter.TryWrite(_categoryName, level, _inner, exception, messageTemplate, args);
            }
            else
            {
                _writer.Write(_categoryName, level, _inner, exception, messageTemplate, args);
                written = true;
            }
        }

        // Only a failure that was actually written (or spilled) is owned; a dropped one stays reportable.
        if (written)
        {
            lease.Complete();
        }
    }

    private void RecordTrace(string level, string template, object?[] args, Exception? ex = null)
    {
        ITraceSession? session = traceContext?.Current;
        if (session is { IsActive: true })
        {
            string message = string.Format(template.Replace("{", "{{").Replace("}", "}}"), args);
            if (ex != null)
            {
                message += $" | Exception: {ex.Message}";
            }

            session.Record($"[{level}] {message}");
        }
    }

    private IDisposable? BeginExecutionScope(Exception? exception = null)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        ISystemExecutionContext context = _accessor.Get();
        if (context != null && context != SystemExecutionContext.Empty)
        {
            properties[LogPropertyConventions.TenantId] = context.TenantId;
            properties[LogPropertyConventions.UserId] = context.UserId;
            properties[LogPropertyConventions.CorrelationId] = context.CorrelationId;
        }

        if (exception != null)
        {
            properties[LogPropertyConventions.ErrorCode] = Classify(exception).ErrorCode;
        }

        return properties.Count == 0 ? null : _logContext.PushProperties(properties);
    }

    /// <summary>Classifies an exception; a failing classifier must not turn a log call into a throw.</summary>
    private ExceptionClassification Classify(Exception exception)
    {
        try
        {
            return classifier?.Classify(exception) ?? ExceptionClassification.Unknown(exception);
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("MLog.Classify", ex);
            return ExceptionClassification.Unknown(exception);
        }
    }

    private static Dictionary<string, object?> ToProperties(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in pairs)
        {
            if (pair.Key != "{OriginalFormat}")
            {
                properties[pair.Key] = pair.Value;
            }
        }

        return properties;
    }

    private sealed class CombinedScope(IDisposable? left, IDisposable? right) : IDisposable
    {
        public void Dispose()
        {
            right?.Dispose();
            left?.Dispose();
        }
    }
}
