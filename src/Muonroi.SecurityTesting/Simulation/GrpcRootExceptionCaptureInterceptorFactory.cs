using System.Collections;
using System.ComponentModel;
using System.Reflection.Emit;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Runtime hook store used by the dynamically emitted innermost gRPC server interceptor
/// (<see cref="GrpcRootExceptionCaptureInterceptorFactory"/>) to capture unhandled handler exceptions
/// before outer application interceptors run their <c>catch</c>/<c>finally</c> logging or <c>RpcException</c> wrapping.
/// </summary>
/// <remarks>
/// This type is <see langword="public"/> solely so dynamically emitted interceptor subclasses in the
/// runtime dynamic assembly can invoke its hook methods without triggering <see cref="MethodAccessException"/>.
/// It is not intended for direct application use.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class GrpcRootExceptionCaptureStore
{
    private const int MaxActiveSlots = 128;

    private static readonly AsyncLocal<string?> ActiveProbeToken = new();
    private static readonly ConcurrentDictionary<string, CaptureSlot> ActiveSlotsByToken = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, ServerCallContextAccessors> ContextAccessorCache = new();

    /// <summary>
    /// Opens a bounded capture scope correlated to <paramref name="probeToken"/> and <paramref name="grpcMethodPath"/>.
    /// </summary>
    internal static CaptureScope BeginScope(string probeToken, string grpcMethodPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(probeToken);

        string normalizedMethod = NormalizeGrpcMethodPath(grpcMethodPath);
        CaptureSlot slot = new(probeToken, normalizedMethod);

        if (ActiveSlotsByToken.Count >= MaxActiveSlots)
        {
            EvictStaleSlot();
        }

        ActiveSlotsByToken[probeToken] = slot;
        string? previousToken = ActiveProbeToken.Value;
        ActiveProbeToken.Value = probeToken;

        return new CaptureScope(slot, previousToken);
    }

    /// <summary>
    /// Awaits a unary or client-streaming gRPC handler task and records any unhandled exception
    /// before rethrowing it untouched.
    /// </summary>
    /// <typeparam name="TResponse">The gRPC response message type.</typeparam>
    /// <param name="task">The continuation task returned by the gRPC handler.</param>
    /// <param name="serverCallContext">The gRPC <c>ServerCallContext</c> (or method path string).</param>
    /// <returns>The original response produced by <paramref name="task"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static async Task<TResponse> ObserveUnaryTaskAsync<TResponse>(
        Task<TResponse> task,
        object? serverCallContext)
    {
        ArgumentNullException.ThrowIfNull(task);

        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordExceptionCore(ex, serverCallContext);
            throw;
        }
    }

    /// <summary>
    /// Awaits a server-streaming or duplex-streaming gRPC handler task and records any unhandled exception
    /// before rethrowing it untouched.
    /// </summary>
    /// <param name="task">The continuation task returned by the gRPC handler.</param>
    /// <param name="serverCallContext">The gRPC <c>ServerCallContext</c> (or method path string).</param>
    /// <returns>A task representing the completion of <paramref name="task"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static async Task ObserveTaskAsync(
        Task task,
        object? serverCallContext)
    {
        ArgumentNullException.ThrowIfNull(task);

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordExceptionCore(ex, serverCallContext);
            throw;
        }
    }

    /// <summary>
    /// Records an exception thrown synchronously by a gRPC handler before returning a <see cref="Task"/>.
    /// </summary>
    /// <param name="ex">The thrown exception.</param>
    /// <param name="serverCallContext">The gRPC <c>ServerCallContext</c> (or method path string).</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RecordDirectException(
        Exception ex,
        object? serverCallContext)
    {
        ArgumentNullException.ThrowIfNull(ex);
        RecordExceptionCore(ex, serverCallContext);
    }

    internal static bool IsGrpcWrapperException(Exception ex)
    {
        Type exType = ex.GetType();
        string fullName = exType.FullName ?? exType.Name;
        return string.Equals(fullName, "Grpc.Core.RpcException", StringComparison.Ordinal)
            || string.Equals(exType.Name, "RpcException", StringComparison.Ordinal);
    }

    internal static Exception? UnwrapDeepestNonWrapperException(Exception ex)
    {
        Exception? deepest = null;
        Exception? current = ex;
        int depth = 0;

        while (current is not null && depth++ < 16)
        {
            if (current is AggregateException agg && agg.InnerExceptions.Count > 0)
            {
                current = agg.InnerExceptions[0];
                continue;
            }

            if (current is not OperationCanceledException && !IsGrpcWrapperException(current))
            {
                deepest = current;
            }

            current = current.InnerException;
        }

        return deepest;
    }

    private static void RecordExceptionCore(Exception ex, object? serverCallContext)
    {
        if (ex is OperationCanceledException || ActiveSlotsByToken.IsEmpty)
        {
            return;
        }

        Exception? unwrapped = UnwrapDeepestNonWrapperException(ex);
        if (unwrapped is null)
        {
            return;
        }

        (string? grpcMethodPath, string? headerProbeToken) = ExtractContextMetadata(serverCallContext);
        CaptureSlot? targetSlot = ResolveTargetSlot(headerProbeToken, grpcMethodPath);
        targetSlot?.TryRecordFirst(ex);
    }

    private static CaptureSlot? ResolveTargetSlot(string? headerProbeToken, string? grpcMethodPath)
    {
        if (!string.IsNullOrWhiteSpace(headerProbeToken)
            && ActiveSlotsByToken.TryGetValue(headerProbeToken.Trim(), out CaptureSlot? byHeader))
        {
            return byHeader;
        }

        string? localToken = ActiveProbeToken.Value;
        if (!string.IsNullOrWhiteSpace(localToken)
            && ActiveSlotsByToken.TryGetValue(localToken, out CaptureSlot? byLocal))
        {
            return byLocal;
        }

        string normalizedMethod = NormalizeGrpcMethodPath(grpcMethodPath);
        if (!string.IsNullOrWhiteSpace(normalizedMethod))
        {
            CaptureSlot? uniqueMethodMatch = null;
            int methodMatches = 0;
            foreach (CaptureSlot candidate in ActiveSlotsByToken.Values)
            {
                if (string.Equals(candidate.NormalizedMethodPath, normalizedMethod, StringComparison.OrdinalIgnoreCase))
                {
                    uniqueMethodMatch = candidate;
                    methodMatches++;
                }
            }

            if (methodMatches == 1 && uniqueMethodMatch is not null)
            {
                return uniqueMethodMatch;
            }
        }

        if (ActiveSlotsByToken.Count == 1)
        {
            foreach (CaptureSlot single in ActiveSlotsByToken.Values)
            {
                return single;
            }
        }

        return null;
    }

    private static (string? MethodPath, string? HeaderProbeToken) ExtractContextMetadata(object? serverCallContext)
    {
        if (serverCallContext is null)
        {
            return (null, null);
        }

        if (serverCallContext is string rawMethodPath)
        {
            return (rawMethodPath, null);
        }

        try
        {
            ServerCallContextAccessors accessors = ContextAccessorCache.GetOrAdd(
                serverCallContext.GetType(),
                static t => new ServerCallContextAccessors(
                    MethodProperty: t.GetProperty("Method", BindingFlags.Public | BindingFlags.Instance),
                    RequestHeadersProperty: t.GetProperty("RequestHeaders", BindingFlags.Public | BindingFlags.Instance)));

            string? methodPath = accessors.MethodProperty?.GetValue(serverCallContext) as string;
            string? probeToken = TryExtractProbeIdHeader(accessors.RequestHeadersProperty?.GetValue(serverCallContext));
            return (methodPath, probeToken);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcRootExceptionCaptureStore] Failed to extract ServerCallContext metadata: {Message}",
                ex.Message);
            return (null, null);
        }
    }

    private static string? TryExtractProbeIdHeader(object? requestHeaders)
    {
        if (requestHeaders is null)
        {
            return null;
        }

        if (requestHeaders is IDictionary<string, string> dict)
        {
            foreach (KeyValuePair<string, string> kv in dict)
            {
                if (string.Equals(kv.Key, MiddlewareLifecycleProbe.ProbeIdHeaderName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    return kv.Value.Trim();
                }
            }

            return null;
        }

        if (requestHeaders is IEnumerable enumerable)
        {
            foreach (object? entry in enumerable)
            {
                if (entry is null)
                {
                    continue;
                }

                Type entryType = entry.GetType();
                string? key = entryType.GetProperty("Key", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry) as string;
                if (!string.Equals(key, MiddlewareLifecycleProbe.ProbeIdHeaderName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isBinary = entryType.GetProperty("IsBinary", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry) is true;
                if (isBinary)
                {
                    continue;
                }

                string? value = entryType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry) as string;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static string NormalizeGrpcMethodPath(string? grpcMethodPath)
    {
        if (string.IsNullOrWhiteSpace(grpcMethodPath))
        {
            return string.Empty;
        }

        string trimmed = grpcMethodPath.Trim();
        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    private static void EvictStaleSlot()
    {
        string? oldestKey = null;
        long oldestTicks = long.MaxValue;

        foreach (KeyValuePair<string, CaptureSlot> kv in ActiveSlotsByToken)
        {
            if (kv.Value.CreatedTimestamp < oldestTicks)
            {
                oldestTicks = kv.Value.CreatedTimestamp;
                oldestKey = kv.Key;
            }
        }

        if (oldestKey is not null)
        {
            _ = ActiveSlotsByToken.TryRemove(oldestKey, out _);
        }
    }

    private sealed record ServerCallContextAccessors(
        PropertyInfo? MethodProperty,
        PropertyInfo? RequestHeadersProperty);

    internal sealed class CaptureSlot(string probeToken, string normalizedMethodPath)
    {
        private readonly object _sync = new();
        private Exception? _capturedException;

        public string ProbeToken { get; } = probeToken;
        public string NormalizedMethodPath { get; } = normalizedMethodPath;
        public long CreatedTimestamp { get; } = Environment.TickCount64;

        public void TryRecordFirst(Exception ex)
        {
            lock (_sync)
            {
                _capturedException ??= ex;
            }
        }

        public Exception? GetCapturedException()
        {
            lock (_sync)
            {
                return _capturedException;
            }
        }
    }

    internal sealed class CaptureScope : IDisposable
    {
        private readonly CaptureSlot _slot;
        private readonly string? _previousToken;
        private int _disposed;

        internal CaptureScope(CaptureSlot slot, string? previousToken)
        {
            _slot = slot;
            _previousToken = previousToken;
        }

        public Exception? TryGetCapturedException() => _slot.GetCapturedException();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ = ActiveSlotsByToken.TryRemove(_slot.ProbeToken, out _);
            ActiveProbeToken.Value = _previousToken;
        }
    }
}

/// <summary>
/// Dynamically emits (with zero third-party NuGet dependencies via <see cref="System.Reflection.Emit"/>)
/// an innermost <c>Grpc.Core.Interceptors.Interceptor</c> subclass and registers it via
/// <see cref="IPostConfigureOptions{TOptions}"/> on <c>GrpcServiceOptions</c> (and any registered
/// <c>GrpcServiceOptions&lt;TService&gt;</c>) so it executes inside all application interceptors.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal static class GrpcRootExceptionCaptureInterceptorFactory
{
    internal const string DynamicAssemblyName = "Muonroi.SecurityTesting.GrpcCapture.Dynamic";
    private const string GrpcServiceOptionsFullName = "Grpc.AspNetCore.Server.GrpcServiceOptions";
    private const string GrpcInterceptorFullName = "Grpc.Core.Interceptors.Interceptor";

    private static readonly string[] ServerHandlerMethodNames =
    [
        "UnaryServerHandler",
        "ClientStreamingServerHandler",
        "ServerStreamingServerHandler",
        "DuplexStreamingServerHandler"
    ];

    private static readonly object EmitSync = new();
    private static readonly ConcurrentDictionary<Type, Type?> EmittedInterceptorCache = new();
    private static ModuleBuilder? s_dynamicModule;
    private static int s_emittedTypeCounter;

    /// <summary>
    /// Attempts to discover <c>Grpc.AspNetCore.Server.GrpcServiceOptions</c> and
    /// <c>Grpc.Core.Interceptors.Interceptor</c> in the host and register the dynamically emitted
    /// innermost root-exception capture interceptor.
    /// </summary>
    /// <returns><see langword="true"/> if registered; <see langword="false"/> if the host does not use gRPC.</returns>
    internal static bool TryRegisterInnermostInterceptor(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        (Type? grpcServiceOptionsType, List<Type> perServiceOptionsTypes) = DiscoverGrpcServiceOptionsTypes(services);
        if (grpcServiceOptionsType is null)
        {
            return false;
        }

        Type? interceptorBaseType = DiscoverGrpcInterceptorBaseType(grpcServiceOptionsType);
        if (interceptorBaseType is null)
        {
            return false;
        }

        return TryRegisterInnermostInterceptor(services, grpcServiceOptionsType, interceptorBaseType, perServiceOptionsTypes);
    }

    /// <summary>
    /// Registers a dynamically emitted innermost capture interceptor for explicit options and interceptor base types.
    /// </summary>
    internal static bool TryRegisterInnermostInterceptor(
        IServiceCollection services,
        Type grpcServiceOptionsType,
        Type interceptorBaseType,
        IReadOnlyList<Type>? perServiceOptionsTypes = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(grpcServiceOptionsType);
        ArgumentNullException.ThrowIfNull(interceptorBaseType);

        Type? emittedInterceptorType = GetOrEmitInterceptorType(interceptorBaseType);
        if (emittedInterceptorType is null)
        {
            return false;
        }

        services.TryAddSingleton(emittedInterceptorType);
        RegisterPostConfigure(services, grpcServiceOptionsType, emittedInterceptorType, onlyWhenInterceptorsAlreadyPresent: false);

        if (perServiceOptionsTypes is { Count: > 0 })
        {
            foreach (Type perServiceType in perServiceOptionsTypes)
            {
                if (perServiceType != grpcServiceOptionsType)
                {
                    RegisterPostConfigure(services, perServiceType, emittedInterceptorType, onlyWhenInterceptorsAlreadyPresent: true);
                }
            }
        }

        return true;
    }

    internal static Type? GetOrEmitInterceptorType(Type interceptorBaseType)
    {
        ArgumentNullException.ThrowIfNull(interceptorBaseType);
        return EmittedInterceptorCache.GetOrAdd(interceptorBaseType, EmitInterceptorSubclass);
    }

    internal static void AppendInterceptorIfMissing(
        object grpcServiceOptions,
        Type emittedInterceptorType,
        bool onlyWhenInterceptorsAlreadyPresent)
    {
        try
        {
            PropertyInfo? interceptorsProp = grpcServiceOptions.GetType().GetProperty(
                "Interceptors",
                BindingFlags.Public | BindingFlags.Instance);
            object? interceptors = interceptorsProp?.GetValue(grpcServiceOptions);
            if (interceptors is null)
            {
                return;
            }

            int existingCount = 0;
            Type? lastRegisteredType = null;
            if (interceptors is IEnumerable enumerable)
            {
                foreach (object? entry in enumerable)
                {
                    existingCount++;
                    if (entry is not null)
                    {
                        lastRegisteredType = entry.GetType().GetProperty("Type", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry) as Type
                            ?? entry as Type;
                    }
                }
            }

            if (onlyWhenInterceptorsAlreadyPresent && existingCount == 0)
            {
                return;
            }

            if (lastRegisteredType == emittedInterceptorType)
            {
                return;
            }

            Type collectionType = interceptors.GetType();
            MethodInfo? addWithArgs = collectionType.GetMethod(
                "Add",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(Type), typeof(object[])],
                modifiers: null);

            if (addWithArgs is not null)
            {
                _ = addWithArgs.Invoke(interceptors, [emittedInterceptorType, Array.Empty<object>()]);
                return;
            }

            MethodInfo? addSingle = collectionType.GetMethod(
                "Add",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                [typeof(Type)],
                modifiers: null);

            if (addSingle is not null)
            {
                _ = addSingle.Invoke(interceptors, [emittedInterceptorType]);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcRootExceptionCaptureInterceptorFactory] Failed to append innermost interceptor to '{OptionsType}': {Message}",
                grpcServiceOptions.GetType().FullName,
                ex.Message);
        }
    }

    private static void RegisterPostConfigure(
        IServiceCollection services,
        Type optionsType,
        Type emittedInterceptorType,
        bool onlyWhenInterceptorsAlreadyPresent)
    {
        Type postConfigureInterface = typeof(IPostConfigureOptions<>).MakeGenericType(optionsType);
        Type postConfigureImpl = typeof(GrpcRootExceptionCapturePostConfigureOptions<>).MakeGenericType(optionsType);

        bool alreadyRegistered = services.Any(d =>
            d.ServiceType == postConfigureInterface
            && d.ImplementationInstance?.GetType() == postConfigureImpl);
        if (alreadyRegistered)
        {
            return;
        }

        object? instance = Activator.CreateInstance(
            postConfigureImpl,
            emittedInterceptorType,
            onlyWhenInterceptorsAlreadyPresent);
        if (instance is not null)
        {
            services.AddSingleton(postConfigureInterface, instance);
        }
    }

    private static (Type? GlobalOptionsType, List<Type> PerServiceOptionsTypes) DiscoverGrpcServiceOptionsTypes(IServiceCollection services)
    {
        Type? globalOptionsType = null;
        HashSet<Type> perServiceTypes = [];

        foreach (ServiceDescriptor descriptor in services)
        {
            InspectTypeForGrpcOptions(descriptor.ServiceType, ref globalOptionsType, perServiceTypes);
            if (descriptor.ImplementationType is not null)
            {
                InspectTypeForGrpcOptions(descriptor.ImplementationType, ref globalOptionsType, perServiceTypes);
            }
        }

        if (globalOptionsType is null)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic)
                {
                    continue;
                }

                Type? candidate = asm.GetType(GrpcServiceOptionsFullName, throwOnError: false);
                if (candidate is not null)
                {
                    globalOptionsType = candidate;
                    break;
                }
            }
        }

        return (globalOptionsType, [.. perServiceTypes]);
    }

    private static void InspectTypeForGrpcOptions(
        Type type,
        ref Type? globalOptionsType,
        HashSet<Type> perServiceTypes)
    {
        if (string.Equals(type.FullName, GrpcServiceOptionsFullName, StringComparison.Ordinal))
        {
            globalOptionsType ??= type;
            return;
        }

        if (type.BaseType is not null
            && string.Equals(type.BaseType.FullName, GrpcServiceOptionsFullName, StringComparison.Ordinal))
        {
            globalOptionsType ??= type.BaseType;
            perServiceTypes.Add(type);
            return;
        }

        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
            {
                InspectTypeForGrpcOptions(arg, ref globalOptionsType, perServiceTypes);
            }
        }
    }

    private static Type? DiscoverGrpcInterceptorBaseType(Type grpcServiceOptionsType)
    {
        PropertyInfo? interceptorsProp = grpcServiceOptionsType.GetProperty("Interceptors", BindingFlags.Public | BindingFlags.Instance);
        if (interceptorsProp is not null)
        {
            foreach (MethodInfo method in interceptorsProp.PropertyType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!string.Equals(method.Name, "Add", StringComparison.Ordinal) || !method.IsGenericMethodDefinition)
                {
                    continue;
                }

                Type[] genericArgs = method.GetGenericArguments();
                if (genericArgs.Length == 1)
                {
                    Type? constraint = genericArgs[0].GetGenericParameterConstraints().FirstOrDefault();
                    if (constraint is not null)
                    {
                        return constraint;
                    }
                }
            }
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            Type? candidate = asm.GetType(GrpcInterceptorFullName, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    private static Type? EmitInterceptorSubclass(Type interceptorBaseType)
    {
        if (interceptorBaseType.IsSealed || !interceptorBaseType.IsClass)
        {
            return null;
        }

        ConstructorInfo? baseCtor = interceptorBaseType.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            Type.EmptyTypes,
            modifiers: null);
        if (baseCtor is null)
        {
            return null;
        }

        MethodInfo? recordDirectMethod = typeof(GrpcRootExceptionCaptureStore).GetMethod(
            nameof(GrpcRootExceptionCaptureStore.RecordDirectException),
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            [typeof(Exception), typeof(object)],
            modifiers: null);

        MethodInfo? observeUnaryOpenMethod = typeof(GrpcRootExceptionCaptureStore).GetMethod(
            nameof(GrpcRootExceptionCaptureStore.ObserveUnaryTaskAsync),
            BindingFlags.Public | BindingFlags.Static);

        MethodInfo? observeTaskMethod = typeof(GrpcRootExceptionCaptureStore).GetMethod(
            nameof(GrpcRootExceptionCaptureStore.ObserveTaskAsync),
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            [typeof(Task), typeof(object)],
            modifiers: null);

        if (recordDirectMethod is null || observeUnaryOpenMethod is null || observeTaskMethod is null)
        {
            return null;
        }

        try
        {
            lock (EmitSync)
            {
                ModuleBuilder moduleBuilder = GetOrCreateDynamicModule();
                int suffix = Interlocked.Increment(ref s_emittedTypeCounter);
                string emittedTypeName = $"{DynamicAssemblyName}.GrpcRootExceptionCaptureInterceptor_{suffix}";

                TypeBuilder typeBuilder = moduleBuilder.DefineType(
                    emittedTypeName,
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
                    interceptorBaseType);

                // Emit public parameterless constructor delegating to base()
                ConstructorBuilder ctorBuilder = typeBuilder.DefineConstructor(
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    CallingConventions.Standard,
                    Type.EmptyTypes);
                ILGenerator ctorIl = ctorBuilder.GetILGenerator();
                ctorIl.Emit(OpCodes.Ldarg_0);
                ctorIl.Emit(OpCodes.Call, baseCtor);
                ctorIl.Emit(OpCodes.Ret);

                int overriddenCount = 0;
                foreach (string handlerMethodName in ServerHandlerMethodNames)
                {
                    MethodInfo? baseMethod = FindVirtualGenericServerHandler(interceptorBaseType, handlerMethodName);
                    if (baseMethod is null)
                    {
                        continue;
                    }

                    if (EmitServerHandlerOverride(
                            typeBuilder,
                            baseMethod,
                            recordDirectMethod,
                            observeUnaryOpenMethod,
                            observeTaskMethod))
                    {
                        overriddenCount++;
                    }
                }

                if (overriddenCount == 0)
                {
                    return null;
                }

                return typeBuilder.CreateTypeInfo()?.AsType();
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogWarning(
                ex,
                "[GrpcRootExceptionCaptureInterceptorFactory] Failed to emit innermost gRPC capture interceptor for '{BaseType}': {Message}",
                interceptorBaseType.FullName,
                ex.Message);
            return null;
        }
    }

    private static ModuleBuilder GetOrCreateDynamicModule()
    {
        if (s_dynamicModule is not null)
        {
            return s_dynamicModule;
        }

        AssemblyName assemblyName = new(DynamicAssemblyName);
        AssemblyBuilder assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(
            assemblyName,
            AssemblyBuilderAccess.Run);
        s_dynamicModule = assemblyBuilder.DefineDynamicModule(DynamicAssemblyName + ".dll");
        return s_dynamicModule;
    }

    private static MethodInfo? FindVirtualGenericServerHandler(Type interceptorBaseType, string methodName)
    {
        foreach (MethodInfo method in interceptorBaseType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!string.Equals(method.Name, methodName, StringComparison.Ordinal)
                || !method.IsVirtual
                || method.IsFinal
                || !method.IsGenericMethodDefinition)
            {
                continue;
            }

            if (method.GetGenericArguments().Length != 2)
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length < 3)
            {
                continue;
            }

            Type continuationType = parameters[^1].ParameterType;
            if (!continuationType.IsGenericType)
            {
                continue;
            }

            MethodInfo? invokeMethod = continuationType.GetGenericTypeDefinition().GetMethod("Invoke");
            if (invokeMethod is null)
            {
                continue;
            }

            return method;
        }

        return null;
    }

    private static bool EmitServerHandlerOverride(
        TypeBuilder typeBuilder,
        MethodInfo baseMethod,
        MethodInfo recordDirectMethod,
        MethodInfo observeUnaryOpenMethod,
        MethodInfo observeTaskMethod)
    {
        Type[] baseGenericArgs = baseMethod.GetGenericArguments();
        ParameterInfo[] baseParameters = baseMethod.GetParameters();

        MethodBuilder methodBuilder = typeBuilder.DefineMethod(
            baseMethod.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            CallingConventions.HasThis);

        string[] genericNames = new string[baseGenericArgs.Length];
        for (int i = 0; i < baseGenericArgs.Length; i++)
        {
            genericNames[i] = baseGenericArgs[i].Name;
        }

        GenericTypeParameterBuilder[] genParams = methodBuilder.DefineGenericParameters(genericNames);
        Dictionary<Type, Type> genericMap = new(baseGenericArgs.Length);

        for (int i = 0; i < baseGenericArgs.Length; i++)
        {
            Type baseArg = baseGenericArgs[i];
            GenericTypeParameterBuilder genParam = genParams[i];
            genericMap[baseArg] = genParam;

            genParam.SetGenericParameterAttributes(baseArg.GenericParameterAttributes);

            Type[] constraints = baseArg.GetGenericParameterConstraints();
            List<Type> interfaceConstraints = [];
            foreach (Type constraint in constraints)
            {
                Type mappedConstraint = SubstituteGenericParameters(constraint, genericMap);
                if (mappedConstraint.IsInterface)
                {
                    interfaceConstraints.Add(mappedConstraint);
                }
                else
                {
                    genParam.SetBaseTypeConstraint(mappedConstraint);
                }
            }

            if (interfaceConstraints.Count > 0)
            {
                genParam.SetInterfaceConstraints([.. interfaceConstraints]);
            }
        }

        Type[] mappedParamTypes = new Type[baseParameters.Length];
        for (int i = 0; i < baseParameters.Length; i++)
        {
            mappedParamTypes[i] = SubstituteGenericParameters(baseParameters[i].ParameterType, genericMap);
        }

        Type mappedReturnType = SubstituteGenericParameters(baseMethod.ReturnType, genericMap);
        methodBuilder.SetParameters(mappedParamTypes);
        methodBuilder.SetReturnType(mappedReturnType);

        // Determine Observe method based on return type (Task<TResponse> vs Task)
        MethodInfo observeMethod;
        if (baseMethod.ReturnType == typeof(Task))
        {
            observeMethod = observeTaskMethod;
        }
        else if (baseMethod.ReturnType.IsGenericType
            && baseMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type responseGenericParam = SubstituteGenericParameters(
                baseMethod.ReturnType.GetGenericArguments()[0],
                genericMap);
            observeMethod = observeUnaryOpenMethod.MakeGenericMethod(responseGenericParam);
        }
        else
        {
            return false;
        }

        Type continuationBaseParamType = baseParameters[^1].ParameterType;
        MethodInfo? openInvoke = continuationBaseParamType.GetGenericTypeDefinition().GetMethod("Invoke");
        if (openInvoke is null)
        {
            return false;
        }

        Type closedContinuationType = mappedParamTypes[^1];
        MethodInfo closedInvoke = TypeBuilder.GetMethod(closedContinuationType, openInvoke);

        int continuationArgIndex = baseParameters.Length; // 1-based IL arg index (0 = this)
        int contextArgIndex = baseParameters.Length - 1;  // ServerCallContext is always immediately before continuation

        ILGenerator il = methodBuilder.GetILGenerator();
        LocalBuilder taskLocal = il.DeclareLocal(mappedReturnType);

        // try { task = continuation.Invoke(arg1, ..., context); }
        // catch (Exception ex) { GrpcRootExceptionCaptureStore.RecordDirectException(ex, context); throw; }
        // return GrpcRootExceptionCaptureStore.Observe*(task, context);
        _ = il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_S, (byte)continuationArgIndex);
        for (int argIdx = 1; argIdx < continuationArgIndex; argIdx++)
        {
            il.Emit(OpCodes.Ldarg_S, (byte)argIdx);
        }

        il.Emit(OpCodes.Callvirt, closedInvoke);
        il.Emit(OpCodes.Stloc, taskLocal);

        il.BeginCatchBlock(typeof(Exception));
        // Caught exception is already on top of the evaluation stack
        il.Emit(OpCodes.Ldarg_S, (byte)contextArgIndex);
        il.Emit(OpCodes.Call, recordDirectMethod);
        il.Emit(OpCodes.Rethrow);
        il.EndExceptionBlock();

        il.Emit(OpCodes.Ldloc, taskLocal);
        il.Emit(OpCodes.Ldarg_S, (byte)contextArgIndex);
        il.Emit(OpCodes.Call, observeMethod);
        il.Emit(OpCodes.Ret);

        return true;
    }

    private static Type SubstituteGenericParameters(Type type, Dictionary<Type, Type> genericMap)
    {
        if (genericMap.TryGetValue(type, out Type? mapped))
        {
            return mapped;
        }

        if (type.IsGenericType)
        {
            Type[] args = type.GetGenericArguments();
            Type[] mappedArgs = new Type[args.Length];
            bool changed = false;
            for (int i = 0; i < args.Length; i++)
            {
                mappedArgs[i] = SubstituteGenericParameters(args[i], genericMap);
                if (mappedArgs[i] != args[i])
                {
                    changed = true;
                }
            }

            if (changed)
            {
                return type.GetGenericTypeDefinition().MakeGenericType(mappedArgs);
            }
        }

        return type;
    }

    internal sealed class GrpcRootExceptionCapturePostConfigureOptions<TOptions>(
        Type interceptorType,
        bool onlyWhenInterceptorsAlreadyPresent) : IPostConfigureOptions<TOptions>
        where TOptions : class
    {
        private readonly Type _interceptorType = interceptorType ?? throw new ArgumentNullException(nameof(interceptorType));

        public void PostConfigure(string? name, TOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            AppendInterceptorIfMissing(options, _interceptorType, onlyWhenInterceptorsAlreadyPresent);
        }
    }
}
