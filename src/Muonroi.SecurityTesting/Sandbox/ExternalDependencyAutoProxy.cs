using System.Collections.Concurrent;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Forensic record of an external infrastructure method call automatically intercepted by
/// <see cref="ExternalDependencyAutoVirtualizer"/> via <see cref="DispatchProxy"/>.
/// </summary>
/// <param name="InterfaceTypeName">Full name of the proxied external infrastructure interface.</param>
/// <param name="MethodName">Invoked method name.</param>
/// <param name="TimestampUtc">UTC timestamp of interception.</param>
public sealed record ExternalProxyCallRecord(
    string InterfaceTypeName,
    string MethodName,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Pure-BCL <see cref="DispatchProxy"/> that dynamically virtualizes external infrastructure interfaces
/// (Redis, Kafka, RabbitMQ, MinIO, S3, Dapper cache providers, session managers, runtime config providers,
/// and output-cache backplanes) in-process so enterprise services can be audited with zero hand-written test stubs.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public class ExternalDependencyAutoProxy : DispatchProxy
{
    private static readonly HashSet<string> BlockingListenerMethodNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ListeningAsync",
        "ListenAsync",
        "StartListeningAsync",
        "PollAsync",
        "ReceiveLoopAsync",
        "Listening",
        "Listen"
    };

    private static readonly string[] StaticSuccessSingletonNames =
    [
        "Success",
        "Succeeded",
        "Ok",
        "Empty"
    ];

    private readonly ConcurrentDictionary<string, object?> _kvStore = new(StringComparer.Ordinal);
    private string _interfaceName = string.Empty;
    private ConcurrentQueue<ExternalProxyCallRecord>? _callLog;

    internal void Initialize(string interfaceName, ConcurrentQueue<ExternalProxyCallRecord> callLog)
    {
        _interfaceName = interfaceName;
        _callLog = callLog;
    }

    /// <summary>
    /// Creates an in-process <see cref="DispatchProxy"/> instance implementing <paramref name="interfaceType"/>.
    /// </summary>
    /// <param name="interfaceType">Target external infrastructure interface type.</param>
    /// <param name="callLog">Shared thread-safe call log recording intercepted calls.</param>
    /// <returns>Proxy instance assignable to <paramref name="interfaceType"/>.</returns>
    public static object CreateForInterface(
        Type interfaceType,
        ConcurrentQueue<ExternalProxyCallRecord> callLog)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        ArgumentNullException.ThrowIfNull(callLog);

        MethodInfo? rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
            ?? throw new InvalidOperationException("DispatchProxy.Create<T, TProxy>() method was not found.");
        MethodInfo createMethod = rawCreate.MakeGenericMethod(interfaceType, typeof(ExternalDependencyAutoProxy));

        object proxy = createMethod.Invoke(null, null)
            ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{interfaceType.FullName}'.");

        ((ExternalDependencyAutoProxy)proxy).Initialize(interfaceType.FullName ?? interfaceType.Name, callLog);
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        _callLog?.Enqueue(new ExternalProxyCallRecord(
            _interfaceName,
            targetMethod.Name,
            DateTimeOffset.UtcNow));

        string methodName = targetMethod.Name;
        Type returnType = targetMethod.ReturnType;
        object?[] safeArgs = args ?? [];

        // Handle Task (non-generic)
        if (returnType == typeof(Task))
        {
            if (BlockingListenerMethodNames.Contains(methodName)
                && TryExtractCancellationToken(safeArgs, out CancellationToken listenerCt))
            {
                return ParkUntilCancelledAsync(listenerCt);
            }

            TryRecordKeyValueMutation(methodName, safeArgs);
            return Task.CompletedTask;
        }

        // Handle ValueTask (non-generic)
        if (returnType == typeof(ValueTask))
        {
            if (BlockingListenerMethodNames.Contains(methodName)
                && TryExtractCancellationToken(safeArgs, out CancellationToken listenerCt))
            {
                return new ValueTask(ParkUntilCancelledAsync(listenerCt));
            }

            TryRecordKeyValueMutation(methodName, safeArgs);
            return ValueTask.CompletedTask;
        }

        // Handle Task<T>
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type innerType = returnType.GetGenericArguments()[0];
            object? value = ResolveReturnValue(methodName, innerType, safeArgs);
            return WrapInCompletedTask(innerType, value);
        }

        // Handle ValueTask<T>
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            Type innerType = returnType.GetGenericArguments()[0];
            object? value = ResolveReturnValue(methodName, innerType, safeArgs);
            return Activator.CreateInstance(returnType, value);
        }

        if (returnType == typeof(void))
        {
            TryRecordKeyValueMutation(methodName, safeArgs);
            return null;
        }

        return ResolveReturnValue(methodName, returnType, safeArgs);
    }

    private void TryRecordKeyValueMutation(string methodName, object?[] args)
    {
        if (args.Length >= 2 && args[0] is string key && !string.IsNullOrWhiteSpace(key))
        {
            if (methodName.StartsWith("Set", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("TrySet", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("Put", StringComparison.OrdinalIgnoreCase))
            {
                _kvStore[key] = args[1];
                return;
            }
        }

        if (args.Length >= 1 && args[0] is string removeKey && !string.IsNullOrWhiteSpace(removeKey)
            && (methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase)
                || methodName.StartsWith("Delete", StringComparison.OrdinalIgnoreCase)))
        {
            _kvStore.TryRemove(removeKey, out _);
        }
    }

    private object? ResolveReturnValue(string methodName, Type targetType, object?[] args)
    {
        // Stateful GetOrSetAsync<T>(key, factory, ...) support
        if (methodName.Contains("GetOrSet", StringComparison.OrdinalIgnoreCase)
            && args.Length >= 2
            && args[0] is string cacheKey)
        {
            if (_kvStore.TryGetValue(cacheKey, out object? cached)
                && (cached is null || targetType.IsInstanceOfType(cached)))
            {
                return cached;
            }

            if (args[1] is Delegate factory)
            {
                try
                {
                    object? produced = factory.DynamicInvoke();
                    if (produced is Task producedTask)
                    {
                        producedTask.GetAwaiter().GetResult();
                        PropertyInfo? resultProp = producedTask.GetType().GetProperty("Result");
                        object? awaited = resultProp?.GetValue(producedTask);
                        if (awaited is not null)
                        {
                            _kvStore[cacheKey] = awaited;
                        }

                        return awaited;
                    }

                    if (produced is not null)
                    {
                        _kvStore[cacheKey] = produced;
                    }

                    return produced;
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Factory delegate for '{Interface}.{Method}' failed; returning safe default: {Message}",
                        _interfaceName,
                        methodName,
                        ex.Message);
                }
            }
        }

        // Stateful Get / TryGet
        if (methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase)
            && args.Length >= 1
            && args[0] is string getKey
            && _kvStore.TryGetValue(getKey, out object? found)
            && found is not null
            && targetType.IsInstanceOfType(found))
        {
            return found;
        }

        if (methodName.StartsWith("TrySet", StringComparison.OrdinalIgnoreCase) && targetType == typeof(bool))
        {
            TryRecordKeyValueMutation(methodName, args);
            return true;
        }

        if (methodName.StartsWith("Set", StringComparison.OrdinalIgnoreCase)
            || methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase))
        {
            TryRecordKeyValueMutation(methodName, args);
        }

        return CreateSafeDefaultValue(targetType);
    }

    private static bool TryExtractCancellationToken(object?[] args, out CancellationToken cancellationToken)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is CancellationToken ct && ct.CanBeCanceled)
            {
                cancellationToken = ct;
                return true;
            }
        }

        cancellationToken = CancellationToken.None;
        return false;
    }

    private static async Task ParkUntilCancelledAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                ex,
                "[ExternalDependencyAutoProxy] Parked listener loop exited cleanly on cancellation.");
        }
    }

    private object? CreateSafeDefaultValue(Type targetType)
    {
        if (targetType == typeof(string))
        {
            return null;
        }

        if (IsScalarValueType(targetType))
        {
            return Activator.CreateInstance(targetType);
        }

        if (targetType.IsArray)
        {
            Type? elementType = targetType.GetElementType();
            return elementType is not null ? Array.CreateInstance(elementType, 0) : null;
        }

        if (targetType.IsGenericType)
        {
            Type genericDef = targetType.GetGenericTypeDefinition();
            Type[] typeArgs = targetType.GetGenericArguments();

            if (genericDef == typeof(IEnumerable<>)
                || genericDef == typeof(IReadOnlyList<>)
                || genericDef == typeof(IReadOnlyCollection<>)
                || genericDef == typeof(IList<>)
                || genericDef == typeof(ICollection<>)
                || genericDef == typeof(List<>))
            {
                return Activator.CreateInstance(typeof(List<>).MakeGenericType(typeArgs));
            }

            if (genericDef == typeof(IDictionary<,>)
                || genericDef == typeof(IReadOnlyDictionary<,>)
                || genericDef == typeof(Dictionary<,>))
            {
                return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeArgs));
            }
        }

        // Resolve static success/ok/empty singletons (e.g., OperateResult.Success, Result.Ok)
        if (TryGetStaticSuccessSingleton(targetType, out object? singletonValue))
        {
            return singletonValue;
        }

        // Recursively proxy public domain/transport interfaces (e.g., IConsumerClientFactory.CreateAsync -> IConsumerClient)
        if (targetType.IsInterface)
        {
            if (CanCreateRecursiveInterfaceProxy(targetType))
            {
                try
                {
                    return CreateForInterface(targetType, _callLog ?? new ConcurrentQueue<ExternalProxyCallRecord>());
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Could not create recursive interface proxy for '{TypeName}': {Message}",
                        targetType.FullName,
                        ex.Message);
                }
            }

            return null;
        }

        if (!targetType.IsAbstract && !typeof(Delegate).IsAssignableFrom(targetType))
        {
            ConstructorInfo? paramless = targetType.GetConstructor(Type.EmptyTypes);
            if (paramless is not null)
            {
                try
                {
                    return Activator.CreateInstance(targetType);
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Could not instantiate '{TypeName}' via parameterless ctor: {Message}",
                        targetType.FullName,
                        ex.Message);
                }
            }

            // For CacheValue<T>-style wrapper structs/classes, pick the shortest public constructor with default args
            if (targetType.Name.Contains("CacheValue", StringComparison.OrdinalIgnoreCase))
            {
                ConstructorInfo? ctor = targetType
                    .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(static c => c.GetParameters().Length)
                    .FirstOrDefault();
                if (ctor is not null)
                {
                    ParameterInfo[] ps = ctor.GetParameters();
                    object?[] ctorArgs = new object?[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                    {
                        ctorArgs[i] = ps[i].ParameterType.IsValueType
                            ? Activator.CreateInstance(ps[i].ParameterType)
                            : null;
                    }

                    try
                    {
                        return ctor.Invoke(ctorArgs);
                    }
                    catch (Exception ex)
                    {
                        NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                            ex,
                            "[ExternalDependencyAutoProxy] Could not instantiate wrapper '{TypeName}': {Message}",
                            targetType.FullName,
                            ex.Message);
                    }
                }
            }

            // Instantiate immutable value-object structs/classes lacking a parameterless ctor
            // (e.g., BrokerAddress(string name, string endpoint)) using safe non-null primitives/strings/URIs
            if (TryInstantiateValueObject(targetType, out object? valueObject))
            {
                return valueObject;
            }
        }

        if (targetType.IsValueType)
        {
            return Activator.CreateInstance(targetType);
        }

        return null;
    }

    private static bool IsScalarValueType(Type targetType)
    {
        if (!targetType.IsValueType)
        {
            return false;
        }

        return targetType.IsPrimitive
            || targetType.IsEnum
            || targetType == typeof(decimal)
            || targetType == typeof(DateTime)
            || targetType == typeof(DateTimeOffset)
            || targetType == typeof(TimeSpan)
            || targetType == typeof(Guid)
            || targetType == typeof(DateOnly)
            || targetType == typeof(TimeOnly)
            || targetType == typeof(CancellationToken)
            || Nullable.GetUnderlyingType(targetType) is not null;
    }

    private static bool TryGetStaticSuccessSingleton(Type targetType, out object? singletonValue)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;

        foreach (string memberName in StaticSuccessSingletonNames)
        {
            PropertyInfo? prop = targetType.GetProperty(memberName, flags);
            if (prop is not null
                && prop.CanRead
                && prop.GetIndexParameters().Length == 0
                && targetType.IsAssignableFrom(prop.PropertyType))
            {
                try
                {
                    object? val = prop.GetValue(null);
                    if (val is not null)
                    {
                        singletonValue = val;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Failed reading static property '{TypeName}.{Member}': {Message}",
                        targetType.FullName,
                        memberName,
                        ex.Message);
                }
            }

            FieldInfo? field = targetType.GetField(memberName, flags);
            if (field is not null && targetType.IsAssignableFrom(field.FieldType))
            {
                try
                {
                    object? val = field.GetValue(null);
                    if (val is not null)
                    {
                        singletonValue = val;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                        ex,
                        "[ExternalDependencyAutoProxy] Failed reading static field '{TypeName}.{Member}': {Message}",
                        targetType.FullName,
                        memberName,
                        ex.Message);
                }
            }
        }

        singletonValue = null;
        return false;
    }

    private static bool CanCreateRecursiveInterfaceProxy(Type targetType)
    {
        if (!targetType.IsInterface
            || targetType.IsGenericTypeDefinition
            || !IsPubliclyAccessible(targetType))
        {
            return false;
        }

        if (targetType == typeof(IDisposable)
            || targetType == typeof(IAsyncDisposable)
            || targetType == typeof(System.Collections.IEnumerable)
            || targetType == typeof(System.Collections.ICollection)
            || targetType == typeof(System.Collections.IList)
            || targetType == typeof(System.Collections.IDictionary)
            || targetType == typeof(IServiceProvider))
        {
            return false;
        }

        string? ns = targetType.Namespace;
        if (!string.IsNullOrWhiteSpace(ns)
            && (string.Equals(ns, "System", StringComparison.Ordinal)
                || ns.StartsWith("System.", StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    private static bool IsPubliclyAccessible(Type type)
    {
        if (type.IsPublic)
        {
            return true;
        }

        return type.IsNestedPublic
            && type.DeclaringType is not null
            && IsPubliclyAccessible(type.DeclaringType);
    }

    private static bool TryInstantiateValueObject(Type targetType, out object? instance)
    {
        ConstructorInfo[] constructors = targetType
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Where(static c => c.GetParameters().Length > 0)
            .OrderBy(static c => c.GetParameters().Length)
            .ToArray();

        foreach (ConstructorInfo ctor in constructors)
        {
            ParameterInfo[] parameters = ctor.GetParameters();
            object?[] ctorArgs = new object?[parameters.Length];
            bool allSupported = true;

            for (int i = 0; i < parameters.Length; i++)
            {
                if (!TryCreateValueObjectCtorArgument(parameters[i], out object? argValue))
                {
                    allSupported = false;
                    break;
                }

                ctorArgs[i] = argValue;
            }

            if (!allSupported)
            {
                continue;
            }

            try
            {
                instance = ctor.Invoke(ctorArgs);
                if (instance is not null)
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                NullLogger<ExternalDependencyAutoProxy>.Instance.LogDebug(
                    ex,
                    "[ExternalDependencyAutoProxy] Could not instantiate value object '{TypeName}': {Message}",
                    targetType.FullName,
                    ex.Message);
            }
        }

        instance = null;
        return false;
    }

    private static bool TryCreateValueObjectCtorArgument(ParameterInfo parameter, out object? value)
    {
        Type paramType = parameter.ParameterType;

        if (paramType == typeof(string))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is string defaultStr && !string.IsNullOrEmpty(defaultStr)
                ? defaultStr
                : "in-memory";
            return true;
        }

        if (paramType == typeof(Uri))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is Uri defaultUri
                ? defaultUri
                : new Uri("http://in-memory.local");
            return true;
        }

        if (paramType == typeof(TimeSpan))
        {
            value = parameter.HasDefaultValue && parameter.DefaultValue is TimeSpan defaultTs
                ? defaultTs
                : TimeSpan.Zero;
            return true;
        }

        if (paramType.IsValueType)
        {
            value = parameter.HasDefaultValue ? parameter.DefaultValue : Activator.CreateInstance(paramType);
            return true;
        }

        value = null;
        return false;
    }

    private static object? WrapInCompletedTask(Type resultType, object? value)
    {
        MethodInfo? rawFromResult = typeof(Task).GetMethod(nameof(Task.FromResult));
        if (rawFromResult is null)
        {
            return Task.CompletedTask;
        }

        MethodInfo fromResult = rawFromResult.MakeGenericMethod(resultType);
        return fromResult.Invoke(null, [value]);
    }
}

/// <summary>
/// Scans an ASP.NET Core <see cref="IServiceCollection"/> during test-host startup and automatically neutralizes
/// external network-bound infrastructure services (Redis, Kafka, RabbitMQ, MinIO, S3, OutputCache backplanes,
/// external session/cache providers) via <see cref="ExternalDependencyAutoProxy"/> so deep runtime simulation
/// boots cleanly without manual mock boilerplate.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal static class ExternalDependencyAutoVirtualizer
{
    public const string ExternalProxyCallsPropertyKey = "Muonroi.SecurityTesting.ExternalProxyCalls";
    public const string NeutralizedHostedServiceTypesPropertyKey = "Muonroi.SecurityTesting.NeutralizedHostedServiceTypes";

    private static readonly string[] ExternalHostedServiceTokens =
    [
        "Redis",
        "Kafka",
        "Rabbit",
        "MassTransit",
        "ServiceBus",
        "Nats",
        "Backplane",
        "EvictSubscriber",
        "Consul",
        "KeyRotationBackgroundJob",
        "RevocationCacheRefreshJob",
        "SyncJob",
        "RetentionJob",
        "AutoCloseJob",
        "AssignmentJob",
        "PollingJob",
        "CleanupJob",
        "HeartbeatJob"
    ];

    private static readonly string[] ExternalInterfaceTokens =
    [
        "Redis",
        "Kafka",
        "Rabbit",
        "ServiceBus",
        "Minio",
        "AmazonS3",
        "BlobStorage",
        "OutputCacheEvict",
        "CacheProvider",
        "RuntimeConfigProvider",
        "SessionManager"
    ];

    public static int VirtualizeExternalDependencies(
        IServiceCollection services,
        IDictionary<string, object?> hostProperties,
        IEnumerable<KeyValuePair<string, string?>>? hostConfigurationOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(hostProperties);

        bool hasLiveLoopbackKafka = HasLiveLoopbackConfigOverride(hostConfigurationOverrides, isKafka: true);
        bool hasLiveLoopbackRedis = HasLiveLoopbackConfigOverride(hostConfigurationOverrides, isKafka: false);

        ConcurrentQueue<ExternalProxyCallRecord> callLog = new();
        hostProperties[ExternalProxyCallsPropertyKey] = callLog;
        List<Type> neutralizedHostedServiceTypes = [];
        hostProperties[NeutralizedHostedServiceTypesPropertyKey] = neutralizedHostedServiceTypes;

        int virtualizedCount = 0;

        // 1. Remove external network-bound IHostedService subscribers (Redis backplanes, Kafka consumers, Consul, etc.)
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor desc = services[i];
            if (desc.ServiceType != typeof(IHostedService))
            {
                continue;
            }

            Type? implType = desc.ImplementationType ?? desc.ImplementationInstance?.GetType();
            string? implName = implType?.FullName
                ?? desc.ImplementationFactory?.Method.DeclaringType?.FullName;

            if (IsExternalHostedService(implName))
            {
                if (implType is not null && !neutralizedHostedServiceTypes.Contains(implType))
                {
                    neutralizedHostedServiceTypes.Add(implType);
                }

                services.RemoveAt(i);
                virtualizedCount++;
            }
        }

        // 2. Replace external infrastructure interfaces with stateful DispatchProxy virtual doubles
        HashSet<Type> proxiedInterfaces = [];
        List<ServiceDescriptor> snapshot = [.. services];

        foreach (ServiceDescriptor desc in snapshot)
        {
            if (desc.IsKeyedService)
            {
                continue;
            }

            Type serviceType = desc.ServiceType;
            if (!serviceType.IsInterface
                || serviceType.IsGenericTypeDefinition
                || !serviceType.IsPublic && !serviceType.IsNestedPublic
                || proxiedInterfaces.Contains(serviceType))
            {
                continue;
            }

            if (IsProtectedFrameworkOrSecurityType(serviceType)
                || IsPreservedSqlStorageInterface(serviceType))
            {
                continue;
            }

            string? implName = desc.ImplementationType?.FullName
                ?? desc.ImplementationInstance?.GetType().FullName;

            if (!MatchesExternalInterfaceToken(serviceType.FullName, hasLiveLoopbackKafka, hasLiveLoopbackRedis)
                && !MatchesExternalInterfaceToken(implName, hasLiveLoopbackKafka, hasLiveLoopbackRedis))
            {
                continue;
            }

            try
            {
                object proxy = ExternalDependencyAutoProxy.CreateForInterface(serviceType, callLog);
                services.RemoveAll(serviceType);
                services.AddSingleton(serviceType, proxy);
                proxiedInterfaces.Add(serviceType);
                virtualizedCount++;
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ExternalDependencyAutoVirtualizer] Could not create DispatchProxy for '{ServiceType}': {Message}",
                    serviceType.FullName,
                    ex.Message);
            }
        }

        return virtualizedCount;
    }

    private static bool HasLiveLoopbackConfigOverride(
        IEnumerable<KeyValuePair<string, string?>>? configOverrides,
        bool isKafka)
    {
        if (configOverrides is null)
        {
            return false;
        }

        bool sawLoopbackHost = false;
        bool sawPort = false;
        bool sawDirectLoopbackEndpoint = false;

        foreach (KeyValuePair<string, string?> kvp in configOverrides)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value))
            {
                continue;
            }

            string key = kvp.Key;
            string val = kvp.Value.Trim();

            if (isKafka)
            {
                if (key.Contains("Kafka", StringComparison.OrdinalIgnoreCase) &&
                    (key.EndsWith(":Enable", StringComparison.OrdinalIgnoreCase) ||
                     key.EndsWith(":Enabled", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                bool isKafkaKey = key.Contains("BootstrapServers", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Kafka", StringComparison.OrdinalIgnoreCase);
                if (isKafkaKey && IsLoopbackAddressWithPort(val))
                {
                    sawDirectLoopbackEndpoint = true;
                }
            }
            else
            {
                if (!key.Contains("Redis", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((key.EndsWith(":Enable", StringComparison.OrdinalIgnoreCase) ||
                     key.EndsWith(":Enabled", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (IsLoopbackAddressWithPort(val))
                {
                    sawDirectLoopbackEndpoint = true;
                }

                if (key.EndsWith(":Host", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(val, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(val, "localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    sawLoopbackHost = true;
                }
                else if (key.EndsWith(":Port", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(val, out int port) &&
                         port > 0)
                {
                    sawPort = true;
                }
            }
        }

        return sawDirectLoopbackEndpoint || (!isKafka && sawLoopbackHost && sawPort);
    }

    private static bool IsLoopbackAddressWithPort(string value)
    {
        foreach (string part in value.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = part;
            int schemeIdx = normalized.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0)
            {
                normalized = normalized[(schemeIdx + 3)..];
            }

            if ((normalized.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase)) &&
                int.TryParse(normalized[(normalized.IndexOf(':') + 1)..].Split('/')[0], out int port) &&
                port > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExternalHostedService(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        if (typeName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || (typeName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !typeName.StartsWith("Muonroi.SecurityTesting.Tests", StringComparison.Ordinal)))
        {
            return false;
        }

        // Preserve SQL outbox/inbox schema bootstrappers and storage initializers while still neutralizing
        // direct broker consumer/backplane hosted services (Kafka, RabbitMQ, Redis, etc.).
        if (typeName.Contains("Bootstrapper", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("StorageInitializer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string token in ExternalHostedServiceTokens)
        {
            if (typeName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProtectedFrameworkOrSecurityType(Type serviceType)
    {
        string? ns = serviceType.Namespace;
        if (string.IsNullOrWhiteSpace(ns))
        {
            return false;
        }

        return ns.StartsWith("System", StringComparison.Ordinal)
            || ns.StartsWith("Microsoft.", StringComparison.Ordinal)
            || string.Equals(ns, "Muonroi.SecurityTesting", StringComparison.Ordinal)
            || (ns.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !ns.StartsWith("Muonroi.SecurityTesting.Tests", StringComparison.Ordinal))
            || ns.StartsWith("Muonroi.Governance", StringComparison.Ordinal)
            || ns.StartsWith("Muonroi.Core.Abstractions", StringComparison.Ordinal);
    }

    private static bool IsPreservedSqlStorageInterface(Type serviceType)
    {
        string name = serviceType.Name;
        if (name.Contains("Blob", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Minio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("S3", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Contains("Inbox", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Outbox", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Storage", StringComparison.OrdinalIgnoreCase)
            || name.Contains("UnitOfWork", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DbContext", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesExternalInterfaceToken(
        string? fullName,
        bool hasLiveLoopbackKafka = false,
        bool hasLiveLoopbackRedis = false)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return false;
        }

        foreach (string token in ExternalInterfaceTokens)
        {
            if (hasLiveLoopbackKafka &&
                string.Equals(token, "Kafka", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (hasLiveLoopbackRedis &&
                (string.Equals(token, "Redis", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(token, "CacheProvider", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (fullName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
