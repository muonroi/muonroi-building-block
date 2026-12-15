using System.Collections;
using Microsoft.Extensions.Hosting;

namespace Muonroi.Mediator.Behaviours;

/// <summary>
/// Security configuration options for <see cref="MDiagnosticsBehavior{TRequest, TResponse}"/>.
/// </summary>
public sealed class MDiagnosticsSecurityOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether external <c>X-Muonroi-Trace</c> HTTP headers
    /// are honored in non-Development environments. Defaults to <c>false</c>.
    /// </summary>
    public bool AllowExternalTraceHeaderInNonDevelopment { get; set; }
}

/// <summary>
/// Represents the MDiagnostics Behavior.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0002", Justification = "traceContext.Current is checked via the traceContext.Begin pattern; null-forgiving required after confirmed non-null context.")]
public sealed class MDiagnosticsBehavior<TRequest, TResponse>(
    IMLog<MDiagnosticsBehavior<TRequest, TResponse>> logger,
    IMTraceContext traceContext,
    ITraceSessionStore sessionStore,
    ISystemExecutionContextAccessor contextAccessor,
    IHttpContextAccessor? httpContextAccessor = null,
    IHostEnvironment? hostEnvironment = null,
    MDiagnosticsSecurityOptions? options = null,
    MSlowCallMonitor? slowCalls = null)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private const string TraceHeader = "X-Muonroi-Trace";
    private const string RedactedValue = "[REDACTED]";
    private const int MaxSanitizeDepth = 5;

    private static readonly ConcurrentDictionary<Type, PropertySensitivityMetadata[]> PropertyMetadataCache = new();

    /// <summary>
    /// Executes the Handle operation.
    /// </summary>
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        ISystemExecutionContext context = contextAccessor.Get();
        ActivationLevel activationLevel = GetActivationLevel();

        string requestName = typeof(TRequest).Name;

        // One "still running" warning when the call passes MLogBoundaryOptions.SlowCallThreshold (off by default).
        using IDisposable? slowCall = slowCalls?.Track(requestName, logger);
        if (activationLevel == ActivationLevel.None)
        {
            // Level 0: one start record, one completion record with the real duration, the failure reported once.
            using IDisposable operation = MExceptionLogScope.BeginOperation();
            Stopwatch elapsed = Stopwatch.StartNew();
            logger.Info("[MEDIATOR] Starting {RequestName} (Session: {CorrelationId})", requestName, context.CorrelationId);
            try
            {
                return await next();
            }
            catch (Exception ex)
            {
                logger.ReportException(ex, "[MEDIATOR] Failed {RequestName} in {Elapsed}ms", requestName, elapsed.ElapsedMilliseconds);
                throw;
            }
            finally
            {
                logger.Info("[MEDIATOR] Finished {RequestName} in {Elapsed}ms", requestName, elapsed.ElapsedMilliseconds);
            }
        }

        // Level 1 or 2: Full Diagnostic Trace
        using IDisposable sessionScope = traceContext.Begin(context.CorrelationId, context.TenantId, context.UserId, activationLevel == ActivationLevel.Deep);
        ITraceSession session = traceContext.Current!;
        using IDisposable nodeScope = session.BeginNode(typeof(TRequest).Name, MTraceNodeType.MediatorRequest);

        // Capture Request Body (unless class-level sensitive; redact property-level sensitive fields)
        if (IsSensitive(typeof(TRequest)) || (request is not null && IsSensitive(request.GetType())))
        {
            session.Record("Request body redacted (Sensitive)");
        }
        else
        {
            session.Record("Request body captured", SanitizePayload(request));
        }

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            TResponse response = await next();

            // Capture Response Body (unless class-level sensitive; redact property-level sensitive fields)
            if (IsSensitive(typeof(TResponse)) || (response is not null && IsSensitive(response.GetType())))
            {
                session.Record("Response body redacted (Sensitive)");
            }
            else
            {
                session.Record("Response body captured", SanitizePayload(response));
            }

            return response;
        }
        catch (Exception ex)
        {
            session.MarkFailed(ex.Message, ex);
            logger.ReportException(ex, "[MEDIATOR] Failed {RequestName} in {Elapsed}ms", requestName, sw.ElapsedMilliseconds);
            throw;
        }
        finally
        {
            // Close node and save session
            sw.Stop();
            MTraceSessionRecord exportedSession = session.Export();
            await sessionStore.SaveAsync(exportedSession, TimeSpan.FromHours(24), cancellationToken);

            logger.Info("[MEDIATOR] [DIAGNOSTICS] Trace captured for {RequestName}. SessionId: {SessionId}", typeof(TRequest).Name, session.SessionId);
        }
    }

    private ActivationLevel GetActivationLevel()
    {
        if (hostEnvironment is not null &&
            !hostEnvironment.IsDevelopment() &&
            options?.AllowExternalTraceHeaderInNonDevelopment != true)
        {
            return ActivationLevel.None;
        }

        if (httpContextAccessor?.HttpContext?.Request.Headers.TryGetValue(TraceHeader, out Microsoft.Extensions.Primitives.StringValues values) == true)
        {
            string value = values.ToString().ToLowerInvariant();
            if (value == "deep")
            {
                return ActivationLevel.Deep;
            }

            if (value == "true")
            {
                return ActivationLevel.Debug;
            }

            if (value == "off")
            {
                return ActivationLevel.None;
            }
        }

        // Fallback or tenant-level check can be added here
        return ActivationLevel.None;
    }

    private static bool IsSensitive(Type type)
    {
        return type.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true);
    }

    private object? SanitizePayload(object? payload)
    {
        if (payload is null)
        {
            return null;
        }

        HashSet<object> visited = new(ReferenceEqualityComparer.Instance);
        return TrySanitizeValue(payload, depth: 0, visited, out object? sanitized)
            ? sanitized
            : payload;
    }

    private bool TrySanitizeValue(
        object value,
        int depth,
        HashSet<object> visited,
        out object? sanitized)
    {
        if (depth > MaxSanitizeDepth)
        {
            sanitized = value;
            return false;
        }

        Type type = value.GetType();
        if (IsLeafType(type))
        {
            sanitized = value;
            return false;
        }

        if (IsSensitive(type))
        {
            sanitized = RedactedValue;
            return true;
        }

        if (!type.IsValueType && !visited.Add(value))
        {
            sanitized = value;
            return false;
        }

        try
        {
            if (value is IDictionary dictionary)
            {
                bool dictChanged = false;
                Dictionary<string, object?> copy = new(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dictionary)
                {
                    string key = entry.Key?.ToString() ?? string.Empty;
                    if (entry.Value is not null &&
                        TrySanitizeValue(entry.Value, depth + 1, visited, out object? sanitizedEntry))
                    {
                        dictChanged = true;
                        copy[key] = sanitizedEntry;
                    }
                    else
                    {
                        copy[key] = entry.Value;
                    }
                }

                sanitized = dictChanged ? copy : value;
                return dictChanged;
            }

            if (value is IEnumerable enumerable and not string)
            {
                bool listChanged = false;
                List<object?> items = [];
                foreach (object? item in enumerable)
                {
                    if (item is not null &&
                        TrySanitizeValue(item, depth + 1, visited, out object? sanitizedItem))
                    {
                        listChanged = true;
                        items.Add(sanitizedItem);
                    }
                    else
                    {
                        items.Add(item);
                    }
                }

                sanitized = listChanged ? items : value;
                return listChanged;
            }

            PropertySensitivityMetadata[] properties = PropertyMetadataCache.GetOrAdd(type, BuildPropertyMetadata);
            if (properties.Length == 0)
            {
                sanitized = value;
                return false;
            }

            bool anyRedacted = false;
            Dictionary<string, object?> snapshot = new(properties.Length, StringComparer.Ordinal);
            foreach (PropertySensitivityMetadata propMeta in properties)
            {
                if (propMeta.IsSensitive)
                {
                    anyRedacted = true;
                    snapshot[propMeta.Property.Name] = RedactedValue;
                    continue;
                }

                if (!TryReadProperty(propMeta.Property, value, out object? propValue))
                {
                    continue;
                }

                if (propValue is not null &&
                    TrySanitizeValue(propValue, depth + 1, visited, out object? nestedSanitized))
                {
                    anyRedacted = true;
                    snapshot[propMeta.Property.Name] = nestedSanitized;
                }
                else
                {
                    snapshot[propMeta.Property.Name] = propValue;
                }
            }

            sanitized = anyRedacted ? snapshot : value;
            return anyRedacted;
        }
        finally
        {
            if (!type.IsValueType)
            {
                visited.Remove(value);
            }
        }
    }

    private bool TryReadProperty(PropertyInfo property, object instance, out object? value)
    {
        try
        {
            value = property.GetValue(instance);
            return true;
        }
        catch (Exception ex)
        {
            logger.Debug(
                "[MEDIATOR] [DIAGNOSTICS] Skipping unreadable property {PropertyName} on {TypeName}: {Error}",
                property.Name,
                instance.GetType().Name,
                ex.Message);
            value = null;
            return false;
        }
    }

    private static PropertySensitivityMetadata[] BuildPropertyMetadata(Type type)
    {
        HashSet<string> sensitiveCtorParams = new(StringComparer.OrdinalIgnoreCase);
        foreach (ConstructorInfo ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                if (!string.IsNullOrEmpty(param.Name) &&
                    param.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true))
                {
                    sensitiveCtorParams.Add(param.Name);
                }
            }
        }

        PropertyInfo[] props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        List<PropertySensitivityMetadata> result = new(props.Length);
        foreach (PropertyInfo prop in props)
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            bool sensitive = prop.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true)
                             || IsSensitive(prop.PropertyType)
                             || sensitiveCtorParams.Contains(prop.Name);

            result.Add(new PropertySensitivityMetadata(prop, sensitive));
        }

        return [.. result];
    }

    private static bool IsLeafType(Type type)
    {
        Type effective = Nullable.GetUnderlyingType(type) ?? type;
        return effective.IsPrimitive
            || effective.IsEnum
            || effective == typeof(string)
            || effective == typeof(decimal)
            || effective == typeof(DateTime)
            || effective == typeof(DateTimeOffset)
            || effective == typeof(TimeSpan)
            || effective == typeof(Guid)
            || effective == typeof(Uri);
    }

    private readonly record struct PropertySensitivityMetadata(PropertyInfo Property, bool IsSensitive);

    private enum ActivationLevel { None, Debug, Deep }
}
