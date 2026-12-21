namespace Muonroi.Logging;

/// <summary>
/// Standalone, zero-ecosystem-dependency implementation of <see cref="IMLog{T}"/> backed by
/// <see cref="ILogger{TCategoryName}"/>, PII masking, bounded payload serialization, ambient scopes,
/// and an optional <see cref="ILogExecutionContextProvider"/>.
/// </summary>
/// <typeparam name="T">The category type for the logger.</typeparam>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class StandaloneMLog<T>(
    ILogger<T> inner,
    IMLogContext logContext,
    IMLogArgumentResolver? resolver = null,
    ILogExecutionContextProvider? executionContextProvider = null,
    IExceptionClassifier? exceptionClassifier = null,
    IInterceptedLogWriter? interceptor = null) : IMLog<T>
{
    private readonly StandaloneMLogCore _core = new(
        typeof(T).FullName ?? "Muonroi.Logging",
        inner ?? throw new ArgumentNullException(nameof(inner)),
        logContext ?? throw new ArgumentNullException(nameof(logContext)),
        resolver ?? new MLogArgumentResolver(),
        executionContextProvider ?? NullLogExecutionContextProvider.Instance,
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

/// <summary>
/// Standalone implementation of <see cref="IMLogFactory"/> without ecosystem dependencies.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class StandaloneMLogFactory(
    ILoggerFactory loggerFactory,
    IMLogContext logContext,
    IMLogArgumentResolver? resolver = null,
    ILogExecutionContextProvider? executionContextProvider = null,
    IExceptionClassifier? exceptionClassifier = null,
    IInterceptedLogWriter? interceptor = null) : IMLogFactory
{
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    private readonly IMLogContext _logContext = logContext ?? throw new ArgumentNullException(nameof(logContext));
    private readonly IMLogArgumentResolver _resolver = resolver ?? new MLogArgumentResolver();
    private readonly ILogExecutionContextProvider _executionContextProvider = executionContextProvider ?? NullLogExecutionContextProvider.Instance;
    private readonly IExceptionClassifier? _exceptionClassifier = exceptionClassifier;
    private readonly IInterceptedLogWriter _interceptor = interceptor ?? new InterceptedLogWriter();

    /// <inheritdoc />
    public IMLog<T> CreateLogger<T>()
    {
        return new StandaloneMLog<T>(
            _loggerFactory.CreateLogger<T>(),
            _logContext,
            _resolver,
            _executionContextProvider,
            _exceptionClassifier,
            _interceptor);
    }

    /// <inheritdoc />
    public IMLog CreateLogger(string categoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        return new StandaloneMLogNonGeneric(
            categoryName,
            _loggerFactory.CreateLogger(categoryName),
            _logContext,
            _resolver,
            _executionContextProvider,
            _exceptionClassifier,
            _interceptor);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _loggerFactory.Dispose();
    }
}

/// <summary>
/// Zero-DI factory helpers for creating standalone <see cref="IMLog{T}"/> instances and ECS-ready
/// <see cref="ILoggerFactory"/> instances without a dependency injection container.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public static class MLogger
{
    /// <summary>
    /// Wraps an existing <see cref="ILogger{TCategoryName}"/> in a standalone <see cref="IMLog{T}"/> with
    /// automatic PII masking, bounded payload serialization, and ambient scope support.
    /// </summary>
    /// <typeparam name="T">The category type for the logger.</typeparam>
    /// <param name="inner">The underlying Microsoft.Extensions.Logging logger.</param>
    /// <param name="masking">Optional PII masking options. Defaults to <see cref="MLogMaskingOptions"/>.</param>
    /// <param name="payload">Optional payload serialization bounds. Defaults to <see cref="MLogPayloadOptions"/>.</param>
    /// <returns>A ready-to-use <see cref="IMLog{T}"/> instance.</returns>
    public static IMLog<T> Create<T>(
        ILogger<T> inner,
        MLogMaskingOptions? masking = null,
        MLogPayloadOptions? payload = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        var masker = new MLogMasker(masking ?? new MLogMaskingOptions());
        var serializer = new MLogPayloadSerializer(payload ?? new MLogPayloadOptions(), masker);
        var resolver = new MLogArgumentResolver(masker, serializer);
        var writer = new InterceptedLogWriter(masker: masker, serializer: serializer);
        var logContext = new MLogContext(new SingleLoggerFactory(inner), masker, serializer);

        return new StandaloneMLog<T>(
            inner,
            logContext,
            resolver,
            NullLogExecutionContextProvider.Instance,
            exceptionClassifier: null,
            interceptor: writer);
    }

    /// <summary>
    /// Creates an <see cref="ILoggerFactory"/> configured with Muonroi standalone logging services.
    /// Combine with <paramref name="configure"/> to attach providers such as <c>AddMuonroiEcsConsole()</c>.
    /// </summary>
    /// <param name="configure">Optional callback to configure logging providers, minimum levels, or formatters.</param>
    /// <param name="useAsyncQueue">Whether to register the async priority log queue. Defaults to <see langword="false"/> for zero-host factories.</param>
    /// <returns>A configured <see cref="ILoggerFactory"/> instance.</returns>
    public static ILoggerFactory CreateEcsFactory(Action<ILoggingBuilder>? configure = null, bool useAsyncQueue = false)
    {
        return LoggerFactory.Create(builder =>
        {
            builder.AddMuonroiStandaloneLogging(useAsyncQueue: useAsyncQueue);
            configure?.Invoke(builder);
        });
    }

    private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}

internal sealed class StandaloneMLogNonGeneric(
    string categoryName,
    ILogger inner,
    IMLogContext logContext,
    IMLogArgumentResolver resolver,
    ILogExecutionContextProvider executionContextProvider,
    IExceptionClassifier? exceptionClassifier,
    IInterceptedLogWriter interceptor) : IMLog
{
    private readonly StandaloneMLogCore _core = new(
        categoryName,
        inner,
        logContext,
        resolver,
        executionContextProvider,
        exceptionClassifier,
        interceptor);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _core.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _core.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => _core.Log(logLevel, eventId, state, exception, formatter);

    public IMLogContextScope BeginProperty(string key, object? value) => _core.BeginProperty(key, value);

    public void Info(string messageTemplate, params object?[] args) => _core.Info(messageTemplate, args);

    public void Warn(string messageTemplate, params object?[] args) => _core.Warn(messageTemplate, args);

    public void Error(Exception? ex, string messageTemplate, params object?[] args) => _core.Error(ex, messageTemplate, args);

    public void Debug(string messageTemplate, params object?[] args) => _core.Debug(messageTemplate, args);

    public void InfoTrace(string messageTemplate, params object?[] args) => _core.InfoTrace(messageTemplate, args);

    public void InfoContext(string message, object? request = null, object? result = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.InfoContext(message, request, result, memberName, filePath, lineNumber);

    public void ErrorContext(Exception ex, string message, object? request = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.ErrorContext(ex, message, request, memberName, filePath, lineNumber);

    public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, [CallerMemberName] string memberName = "", [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        => _core.Audit(action, objectType, objectId, isSuccess, previousStatus, newStatus, extraData, memberName, filePath, lineNumber);
}

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
internal sealed class StandaloneMLogCore : IMLog
{
    private const string InfoContextTemplate =
        "{Message} | Caller: {CallerMemberName} at {CallerFilePath}:{CallerLineNumber} | Request: {@Request} | Result: {@Result}";
    private const string ErrorContextTemplate =
        "{Message} | ErrorCode: {ErrorCode} | Retryable: {Retryable} | Caller: {CallerMemberName} at {CallerFilePath}:{CallerLineNumber} | Request: {@Request}";
    private const string AuditTemplate =
        "Audit: {AuditAction} on {ObjectType} {ObjectId} | Success: {IsSuccess} | Prev: {PreviousStatus} | New: {NewStatus} | Data: {@ExtraData} | Caller: {CallerMemberName}";

    private readonly string _categoryName;
    private readonly ILogger _inner;
    private readonly IMLogContext _logContext;
    private readonly IMLogArgumentResolver _resolver;
    private readonly ILogExecutionContextProvider _executionContextProvider;
    private readonly IExceptionClassifier? _classifier;
    private readonly IInterceptedLogWriter _writer;

    public StandaloneMLogCore(
        string categoryName,
        ILogger inner,
        IMLogContext logContext,
        IMLogArgumentResolver resolver,
        ILogExecutionContextProvider executionContextProvider,
        IExceptionClassifier? classifier,
        IInterceptedLogWriter writer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(logContext);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(executionContextProvider);
        ArgumentNullException.ThrowIfNull(writer);

        _categoryName = categoryName;
        _inner = inner;
        _logContext = logContext;
        _resolver = resolver;
        _executionContextProvider = executionContextProvider;
        _classifier = classifier;
        _writer = writer;
    }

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
    }

    public void Warn(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Warning, null, messageTemplate, args);
    }

    public void Error(Exception? ex, string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Error, ex, messageTemplate, args);
    }

    public void Debug(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Debug, null, messageTemplate, args);
    }

    public void InfoTrace(string messageTemplate, params object?[] args)
    {
        Emit(LogLevel.Trace, null, messageTemplate, args);
    }

    public void InfoContext(string message, object? request = null, object? result = null, string memberName = "", string filePath = "", int lineNumber = 0)
    {
        if (!_inner.IsEnabled(LogLevel.Information))
        {
            return;
        }

        Emit(LogLevel.Information, null, InfoContextTemplate,
            [message, memberName, filePath, lineNumber, _resolver.Resolve(request), _resolver.Resolve(result)]);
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
    }

    private void Emit(LogLevel level, Exception? exception, string messageTemplate, object?[] args)
    {
        // Disabled level: skip context capture entirely (no provider call, no scope allocation).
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

    private IDisposable? BeginExecutionScope(Exception? exception = null)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        LogExecutionContextSnapshot snapshot = _executionContextProvider.GetCurrent();
        if (!snapshot.IsEmpty)
        {
            if (!string.IsNullOrEmpty(snapshot.TenantId))
            {
                properties[LogPropertyConventions.TenantId] = snapshot.TenantId;
            }

            if (!string.IsNullOrEmpty(snapshot.UserId))
            {
                properties[LogPropertyConventions.UserId] = snapshot.UserId;
            }

            if (!string.IsNullOrEmpty(snapshot.CorrelationId))
            {
                properties[LogPropertyConventions.CorrelationId] = snapshot.CorrelationId;
            }

            if (!string.IsNullOrEmpty(snapshot.RequestId))
            {
                properties["request.id"] = snapshot.RequestId;
            }
        }

        if (exception != null)
        {
            properties[LogPropertyConventions.ErrorCode] = Classify(exception).ErrorCode;
        }

        return properties.Count == 0 ? null : _logContext.PushProperties(properties);
    }

    private ExceptionClassification Classify(Exception exception)
    {
        try
        {
            return _classifier?.Classify(exception) ?? ExceptionClassification.Unknown(exception);
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("StandaloneMLog.Classify", ex);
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
